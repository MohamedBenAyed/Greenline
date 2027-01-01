namespace Greenline.Engine;

/// <summary>
/// The continuous-testing loop:
///   change → sync shadow copy → build → instrument → pick tests → run (parallel) → report
/// A save during a cycle cancels it: a new one starts with the changes of both.
/// </summary>
public sealed class GreenlineEngine : IDisposable
{
    private sealed class Request
    {
        public bool Initial;
        public bool Force;
        public bool Changed;
        public HashSet<string>? Ids;
    }

    private readonly EngineOptions _options;
    private readonly Protocol _protocol;
    private readonly ShadowWorkspace _shadow;
    private readonly CoverageStore _store;
    private readonly Instrumenter _instrumenter;
    private readonly TestRunner _runner;
    private readonly PathMapper _mapper;
    private readonly SemaphoreSlim _signal = new(0);
    private readonly string _shadowRoot;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<string> _pendingChanges = new(Paths.Comparer);
    private readonly HashSet<string> _reportedProblems = new(StringComparer.Ordinal);

    private Request _pending = new();
    private bool _autoRun;
    private bool _structureDirty = true;
    private bool _needsBuild = true;
    /// <summary>True until a build succeeds after the last change to a project or NuGet file.</summary>
    private bool _needsRestore = true;
    private bool _firstRunDone;
    /// <summary>When the first cycle since the last successful build was cancelled, if any.</summary>
    private DateTime? _cancelledAt;
    private ProjectCatalog? _catalog;
    private Task? _loop;
    /// <summary>The running cycle, null between cycles. Guarded by <see cref="_gate"/>.</summary>
    private CancellationTokenSource? _cycle;
    private Task _cancelling = Task.CompletedTask;

    public GreenlineEngine(EngineOptions options, Protocol protocol)
    {
        _options = options;
        _protocol = protocol;
        _autoRun = options.AutoRun;

        var shadowRoot = options.ResolveShadowRoot();
        ShadowRootGuard.Prepare(shadowRoot, options.WorkspaceRoot, options.UsesDefaultShadowRoot);
        // Resolve symlinks (macOS /var → /private/var) so paths match what the compiler writes in PDBs.
        shadowRoot = Paths.RealPath(shadowRoot);
        _shadowRoot = shadowRoot;
        var stateDirectory = Path.Combine(shadowRoot, "state");
        _shadow = new ShadowWorkspace(options.WorkspaceRoot, Path.Combine(shadowRoot, "src"));
        _store = new CoverageStore(Path.Combine(stateDirectory, "points.json"));
        if (!_store.LoadedFromDisk)
        {
            // Instrumented binaries without their point map are useless: start clean.
            _shadow.Reset();
        }

        _instrumenter = new Instrumenter(_store, _shadow.Root);
        _runner = new TestRunner(options, Path.Combine(stateDirectory, "runs"));
        _mapper = new PathMapper(_shadow.Root, options.WorkspaceRoot);
        Log.Write($"Workspace: {options.WorkspaceRoot}");
        Log.Write($"Shadow copy: {_shadow.Root}");
    }

    /// <summary>Deletes the shadow copy (build outputs, instrumented binaries, coverage map).</summary>
    /// <param name="force">The user agreed to delete a folder without marker. Ignored for a folder set with greenline.shadowRoot.</param>
    public static void CleanShadowCopy(EngineOptions options, bool force) =>
        ShadowRootGuard.Delete(options.ResolveShadowRoot(), adoptUnmarked: force && options.UsesDefaultShadowRoot);

    public void Start()
    {
        lock (_gate) _pending.Initial = true;
        _signal.Release();
        _loop = Task.Run(() => LoopAsync());
    }

    public void NotifyChanged()
    {
        lock (_gate)
        {
            _pending.Changed = true;
            if (!_autoRun) return; // remembered, picked up on resume
            // Its results would already be out of date. Killing processes takes time: not on this thread.
            if (_cycle is { IsCancellationRequested: false }) _cancelling = _cycle.CancelAsync();
        }
        _signal.Release();
    }

    public void RunAll()
    {
        lock (_gate) _pending.Force = true;
        _signal.Release();
    }

    public void RunTests(IReadOnlyCollection<string> ids)
    {
        lock (_gate) (_pending.Ids ??= new HashSet<string>(StringComparer.Ordinal)).UnionWith(ids);
        _signal.Release();
    }

    public void SetAutoRun(bool enabled)
    {
        lock (_gate)
        {
            _autoRun = enabled;
            if (enabled) _pending.Changed = true;
        }
        _protocol.Status(enabled ? "idle" : "paused", enabled ? "Auto-run on" : "Auto-run paused");
        if (enabled) _signal.Release();
    }

    private async Task LoopAsync()
    {
        var token = _lifetime.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(token);
                // Debounce: wait until saves stop for a moment.
                while (await _signal.WaitAsync(_options.DebounceMs, token))
                {
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }

            Request request;
            bool autoRun;
            var cycle = CancellationTokenSource.CreateLinkedTokenSource(token);
            lock (_gate)
            {
                _cycle = cycle;
                request = _pending;
                _pending = new Request();
                autoRun = _autoRun;
            }

            try
            {
                await RunCycleAsync(request, autoRun, cycle.Token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) when (cycle.IsCancellationRequested)
            {
                Resume(request);
            }
            catch (Exception ex)
            {
                Log.Write(ex.ToString());
                _protocol.Status("error", ex.Message);
            }
            finally
            {
                Task cancelling;
                lock (_gate)
                {
                    _cycle = null;
                    cancelling = _cancelling;
                }
                await cancelling;
                cycle.Dispose();
            }
        }
    }

    /// <summary>
    /// Gives what a cancelled cycle had to do to the next one, which the save that cancelled it has already requested.
    /// Its changed files are still in <see cref="_pendingChanges"/>: they are only cleared when a run ends.
    /// </summary>
    private void Resume(Request cancelled)
    {
        _cancelledAt ??= DateTime.UtcNow;
        _needsBuild = true;
        lock (_gate)
        {
            _pending.Initial |= cancelled.Initial;
            _pending.Force |= cancelled.Force;
            _pending.Changed |= cancelled.Changed;
            if (cancelled.Ids != null) (_pending.Ids ??= new HashSet<string>(StringComparer.Ordinal)).UnionWith(cancelled.Ids);
        }
        _protocol.Log("Files saved: current cycle cancelled, starting again");
        _protocol.Send(new { type = "cycleCancelled" });
    }

    private async Task RunCycleAsync(Request request, bool autoRun, CancellationToken ct)
    {
        var automatic = (request.Changed || request.Initial) && autoRun;

        _protocol.Status("syncing", request.Initial ? "Copying workspace…" : "Syncing changes…");
        ShadowRootGuard.EnsureMarked(_shadowRoot);
        var changed = await Task.Run(() => _shadow.Sync(), ct);
        _pendingChanges.UnionWith(changed);
        if (changed.Any(Paths.IsProjectFile)) _structureDirty = true;
        if (changed.Any(Paths.IsBuildRelevant)) _needsBuild = true;
        if (changed.Any(Paths.IsRestoreRelevant)) _needsRestore = true;

        if (!_needsBuild && !request.Force && request.Ids == null && !request.Initial)
        {
            _protocol.Status(autoRun ? "idle" : "paused", "Up to date");
            return;
        }

        if (_structureDirty || _catalog == null)
        {
            _catalog = ProjectCatalog.Load(_shadow.Root, _options.Solution);
            _protocol.Log($"{_catalog.Projects.Count} project(s), {_catalog.TestProjects.Count()} test project(s)"
                          + (_catalog.SolutionPath != null ? $", solution {Path.GetFileName(_catalog.SolutionPath)}" : string.Empty));
        }

        if (!_catalog.TestProjects.Any())
        {
            _protocol.Status("idle", "No test project found");
            Problem("noTestProject", null,
                "No test project found in this folder. Greenline looks for projects that reference a test framework " +
                "(xUnit, NUnit, MSTest, Microsoft.Testing.Platform) or whose name ends with \".Tests\". " +
                "If your solution is in another folder, open that folder or set \"greenline.solution\".");
            return;
        }

        // ---- Build ----------------------------------------------------------------------
        _protocol.Status("building", "Building…");
        _protocol.Log(_needsRestore ? "Building with NuGet restore" : "Building without NuGet restore");
        if (_cancelledAt is { } cancelledAt) Builder.DeleteUnfinishedOutputs(_catalog, cancelledAt);
        var build = await Builder.BuildAsync(_options, _catalog, _needsRestore, afterCancel: _cancelledAt != null, ct);
        if (!build.Success)
        {
            _needsBuild = true;
            _protocol.Send(new
            {
                type = "buildFailed",
                errors = build.Errors.Select(e => new { file = _mapper.ToWorkspace(e.File), line = e.Line, column = e.Column, code = e.Code, message = e.Message }),
                output = _mapper.MapText(build.OutputTail),
            });
            _protocol.Status("buildFailed", build.Errors.Count > 0 ? $"Build failed ({build.Errors.Count} error(s))" : "Build failed");
            if (build.OutputTail.Contains("compatible .NET SDK", StringComparison.OrdinalIgnoreCase)
                || build.OutputTail.Contains("NETSDK1045", StringComparison.Ordinal))
            {
                Problem("sdkMissing", null,
                    "The .NET SDK this solution needs is not installed (see global.json or the target framework). " +
                    "Install it from https://dotnet.microsoft.com/download, then restart the Greenline engine.");
            }
            return;
        }
        _needsBuild = false;
        _needsRestore = false;
        _cancelledAt = null;

        if (_structureDirty || _catalog.TestProjects.Any(p => p.TargetPath == null))
        {
            _protocol.Status("building", "Locating test assemblies…");
            await _catalog.ResolveTargetPathsAsync(_options, ct);
            _structureDirty = false;
        }

        var runnable = RunnableTestProjects(_catalog);
        if (runnable.Count == 0)
        {
            _protocol.Status("idle", "No test project Greenline can run");
            return;
        }

        // ---- Instrument + discover --------------------------------------------------------
        _protocol.Status("instrumenting", "Instrumenting…");
        var active = new HashSet<int>();
        foreach (var project in runnable)
        {
            ct.ThrowIfCancellationRequested();
            if (project.TargetPath is null || !File.Exists(project.TargetPath)) continue;
            var tests = await Task.Run(() => _instrumenter.ProcessOutputDirectory(project, _catalog.AssemblyNames, active), ct);
            _store.UpdateDiscovery(project.Name, tests);
        }
        ct.ThrowIfCancellationRequested();
        _store.ActivePoints = active;
        _store.Save();
        SendState(Array.Empty<string>());

        // ---- Select tests ----------------------------------------------------------------
        var all = _store.Tests.Keys.ToHashSet(StringComparer.Ordinal);
        var selected = new HashSet<string>(StringComparer.Ordinal);
        if (request.Force)
        {
            selected.UnionWith(all);
        }
        else
        {
            if (request.Ids != null) selected.UnionWith(request.Ids.Where(all.Contains));
            if (automatic)
            {
                selected.UnionWith(!_firstRunDone || !_options.ImpactedOnly ? all : _store.SelectImpacted(_pendingChanges));
            }
        }

        if (selected.Count == 0)
        {
            if (automatic) _pendingChanges.Clear();
            _protocol.Status(autoRun ? "idle" : "paused", automatic ? "Up to date — no impacted test" : Summary());
            return;
        }

        // ---- Run ------------------------------------------------------------------------
        _protocol.Send(new { type = "runStarted", ids = selected });
        _protocol.Status("running", $"Running {selected.Count} test(s)…");

        var work = runnable
            .Where(p => p.TargetPath != null)
            .Select(p =>
            {
                var projectTests = _store.TestsOfProject(p.Name).ToList();
                var chosen = projectTests.Where(t => selected.Contains(t.Id)).ToList();
                return (Project: p, Tests: chosen, Total: projectTests.Count);
            })
            .Where(w => w.Tests.Count > 0)
            .ToList();

        var pointCount = _store.PointCount;
        using var throttle = new SemaphoreSlim(_options.MaxParallel);
        var outputs = await Task.WhenAll(work.Select(async w =>
        {
            await throttle.WaitAsync(ct);
            try
            {
                var output = await _runner.RunAsync(w.Project, w.Tests.Count == w.Total ? null : w.Tests, w.Total, pointCount, ct);
                // Tell the extension right away, without waiting for the other projects.
                var failed = output.Results.Where(r => r.Outcome == "failed").Select(r => r.FullName).ToList();
                if (failed.Count > 0 || output.Error != null)
                {
                    _protocol.Send(new { type = "testsFailed", project = w.Project.Name, ids = failed, error = output.Error });
                }
                return output;
            }
            finally
            {
                throttle.Release();
            }
        }));

        ct.ThrowIfCancellationRequested();
        var ran = new List<string>();
        foreach (var output in outputs) ran.AddRange(_store.ApplyRun(output));

        if (request.Force || automatic)
        {
            _pendingChanges.Clear();
            _firstRunDone = true;
        }

        SendState(ran);
        _protocol.Status(autoRun ? "idle" : "paused", Summary());
    }

    /// <summary>Test projects Greenline can run; explains the others to the user once.</summary>
    private List<ProjectInfo> RunnableTestProjects(ProjectCatalog catalog)
    {
        var runnable = new List<ProjectInfo>();
        foreach (var project in catalog.TestProjects)
        {
            if (project.TargetPath is null || !File.Exists(project.TargetPath))
            {
                Problem("unsupportedProject", project.Name,
                    $"{project.Name}: Greenline could not find its built test assembly, so its tests are skipped. See the Greenline output for details.");
                continue;
            }

            if (string.Equals(project.FrameworkIdentifier, ".NETFramework", StringComparison.OrdinalIgnoreCase))
            {
                Problem("unsupportedProject", project.Name,
                    $"{project.Name} targets .NET Framework. Greenline only runs tests on .NET (Core) 3.1 and later, so this project is skipped.");
                continue;
            }

            switch (TestRunner.Detect(project))
            {
                case TestRunnerKind.Unsupported:
                    Problem("unsupportedProject", project.Name,
                        $"{project.Name}: no test runner found in its build output, so it is skipped. Reference Microsoft.NET.Test.Sdk " +
                        "with a test adapter (VSTest), or use Microsoft.Testing.Platform.");
                    continue;
                case TestRunnerKind.TestingPlatform when !TestRunner.HasTrxReport(project):
                    Problem("trxMissing", project.Name,
                        $"{project.Name} uses Microsoft.Testing.Platform without the TRX report extension, so Greenline can't read its results. " +
                        "Add the NuGet package Microsoft.Testing.Extensions.TrxReport to the project.");
                    continue;
            }

            runnable.Add(project);
        }
        return runnable;
    }

    /// <summary>Tells the extension about a setup problem it should show to the user (once per code and project).</summary>
    private void Problem(string code, string? project, string message)
    {
        if (!_reportedProblems.Add(code + "|" + project)) return;
        _protocol.Log("Problem: " + message);
        _protocol.Send(new { type = "problem", code, project, message });
    }

    private string Summary()
    {
        var tests = _store.Tests.Values;
        var passed = tests.Sum(t => t.Cases.Passed);
        var failed = tests.Sum(t => t.Cases.Failed);
        var notRun = tests.Count(t => t.Outcome == null);
        return $"{passed} passed, {failed} failed" + (notRun > 0 ? $", {notRun} not run" : string.Empty);
    }

    /// <summary>Full snapshot: tests + results + per-line coverage (with the tests covering each line).</summary>
    private void SendState(IReadOnlyCollection<string> ranIds)
    {
        var tests = _store.Tests.Values
            .OrderBy(t => t.Id, StringComparer.Ordinal)
            .Select(t => new
            {
                id = t.Id,
                label = t.MethodName,
                className = t.ClassName,
                project = t.Project,
                file = t.File == null ? null : _mapper.ToWorkspace(t.File),
                line = t.Line,
                outcome = t.Outcome,
                cases = new { passed = t.Cases.Passed, failed = t.Cases.Failed, skipped = t.Cases.Skipped },
                durationMs = t.DurationMs,
                message = t.Message == null ? null : _mapper.MapText(t.Message),
                stack = t.Stack == null ? null : _mapper.MapText(t.Stack),
                output = t.Output,
            })
            .ToList();

        var testIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var testIds = new List<string>();
        var covered = new Dictionary<string, SortedDictionary<int, HashSet<int>>>(Paths.Comparer);

        foreach (var (testId, hits) in _store.Coverage)
        {
            if (!_store.Tests.ContainsKey(testId)) continue;
            if (!testIndex.TryGetValue(testId, out var index))
            {
                index = testIds.Count;
                testIds.Add(testId);
                testIndex[testId] = index;
            }

            foreach (var pointId in hits)
            {
                if (!_store.ActivePoints.Contains(pointId)) continue;
                var point = _store.GetPoint(pointId);
                if (point == null) continue;
                if (!covered.TryGetValue(point.File, out var lines)) covered[point.File] = lines = new SortedDictionary<int, HashSet<int>>();
                if (!lines.TryGetValue(point.Line, out var set)) lines[point.Line] = set = new HashSet<int>();
                set.Add(index);
            }
        }

        var uncovered = new Dictionary<string, SortedSet<int>>(Paths.Comparer);
        foreach (var pointId in _store.ActivePoints)
        {
            var point = _store.GetPoint(pointId);
            if (point == null) continue;
            if (covered.TryGetValue(point.File, out var lines) && lines.ContainsKey(point.Line)) continue;
            if (!uncovered.TryGetValue(point.File, out var set)) uncovered[point.File] = set = new SortedSet<int>();
            set.Add(point.Line);
        }

        var files = covered.Keys.Union(uncovered.Keys, Paths.Comparer)
            .Select(file => new
            {
                path = _mapper.ToWorkspace(file),
                covered = covered.TryGetValue(file, out var lines)
                    ? lines.Select(kv => new object[] { kv.Key, kv.Value.OrderBy(i => i).ToArray() }).ToList()
                    : new List<object[]>(),
                uncovered = uncovered.TryGetValue(file, out var set) ? set.ToArray() : Array.Empty<int>(),
            })
            .ToList();

        _protocol.Send(new
        {
            type = "state",
            ranIds,
            tests,
            coverage = new { testIds, files },
        });
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // shutting down
        }
    }
}
