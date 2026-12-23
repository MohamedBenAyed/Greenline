using System.Text.Json;

namespace Greenline.Engine;

public sealed record PointInfo(string File, int Line);

public sealed record CaseCounts(int Passed, int Failed, int Skipped);

public sealed class TestInfo
{
    public required string Id { get; init; }
    public required string Project { get; init; }
    public required string ClassName { get; init; }
    public required string MethodName { get; init; }
    public string? File { get; set; }
    public int? Line { get; set; }
    public bool Discovered { get; set; }

    /// <summary>passed | failed | skipped | error | null (never run)</summary>
    public string? Outcome { get; set; }

    /// <summary>
    /// It was part of a complete run, but no result has its name: the framework left it out.
    /// Running it again on every save would not change that.
    /// </summary>
    public bool NoResult { get; set; }

    /// <summary>Some of its cases have their own name (NUnit TestName, SetName): a filter on the method would miss them.</summary>
    public bool HasRenamedCases { get; set; }

    /// <summary>Results of its cases in the last run. A test without parameters has one case.</summary>
    public CaseCounts Cases { get; set; } = new(0, 0, 0);

    public double? DurationMs { get; set; }
    public string? Message { get; set; }
    public string? Stack { get; set; }
    public string? Output { get; set; }
}

/// <summary>
/// Holds coverage points (id → file/line), the known tests, their last result
/// and which points each test executed (per-test coverage).
/// </summary>
public sealed class CoverageStore
{
    private readonly string _path;
    private readonly object _lock = new();
    private readonly Dictionary<string, int> _ids = new(Paths.Comparer);
    private readonly List<PointInfo> _points = new();

    public CoverageStore(string path)
    {
        _path = path;
        if (!System.IO.File.Exists(path)) return;
        try
        {
            var points = JsonSerializer.Deserialize<List<PointInfo>>(System.IO.File.ReadAllText(path));
            if (points == null) return;
            foreach (var point in points)
            {
                _ids[Key(point.File, point.Line)] = _points.Count;
                _points.Add(point);
            }
            LoadedFromDisk = true;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            Log.Write($"Ignoring corrupt point map: {ex.Message}");
            _ids.Clear();
            _points.Clear();
        }
    }

    public bool LoadedFromDisk { get; }

    public Dictionary<string, TestInfo> Tests { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, HashSet<int>> Coverage { get; } = new(StringComparer.Ordinal);

    /// <summary>Points present in the currently built assemblies.</summary>
    public HashSet<int> ActivePoints { get; set; } = new();

    public int PointCount
    {
        get { lock (_lock) return _points.Count; }
    }

    private static string Key(string file, int line) => line + "|" + file;

    public int GetPointId(string file, int line)
    {
        lock (_lock)
        {
            var key = Key(file, line);
            if (_ids.TryGetValue(key, out var id)) return id;
            id = _points.Count;
            _points.Add(new PointInfo(file, line));
            _ids[key] = id;
            return id;
        }
    }

    public PointInfo? GetPoint(int id)
    {
        lock (_lock) return (uint)id < (uint)_points.Count ? _points[id] : null;
    }

    public void Save()
    {
        List<PointInfo> snapshot;
        lock (_lock) snapshot = new List<PointInfo>(_points);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        System.IO.File.WriteAllText(temp, JsonSerializer.Serialize(snapshot));
        System.IO.File.Move(temp, _path, overwrite: true);
    }

    public IEnumerable<TestInfo> TestsOfProject(string project) => Tests.Values.Where(t => t.Project == project);

    public void UpdateDiscovery(string project, IReadOnlyCollection<TestInfo> discovered)
    {
        var ids = new HashSet<string>(discovered.Select(d => d.Id), StringComparer.Ordinal);
        foreach (var stale in TestsOfProject(project).Where(t => t.Discovered && !ids.Contains(t.Id)).Select(t => t.Id).ToList())
        {
            Tests.Remove(stale);
            Coverage.Remove(stale);
        }

        foreach (var test in discovered)
        {
            if (Tests.TryGetValue(test.Id, out var existing) && existing.Project == project)
            {
                existing.File = test.File;
                existing.Line = test.Line;
                existing.Discovered = true;
                existing.HasRenamedCases |= test.HasRenamedCases;
            }
            else
            {
                Tests[test.Id] = test;
            }
        }
    }

    /// <summary>
    /// V3 impact analysis: which tests can be affected by these changed files?
    ///  - tests that never ran, failed or errored (not the ones that already ran without giving a result)
    ///  - tests declared in a changed file
    ///  - tests whose last run executed a line of a changed file
    /// Any project/build file change → everything.
    /// </summary>
    public HashSet<string> SelectImpacted(IEnumerable<string> changedFiles)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var relevant = changedFiles.Where(Paths.IsBuildRelevant).ToList();
        if (relevant.Count == 0) return result;

        if (relevant.Any(f => !Paths.IsCode(f)))
        {
            result.UnionWith(Tests.Keys);
            return result;
        }

        var changed = new HashSet<string>(relevant.Select(Paths.Normalize), Paths.Comparer);
        var changedPoints = new HashSet<int>();
        lock (_lock)
        {
            for (var i = 0; i < _points.Count; i++)
            {
                if (changed.Contains(_points[i].File)) changedPoints.Add(i);
            }
        }

        foreach (var test in Tests.Values)
        {
            if (test.Outcome is "failed" or "error"
                || (test.Outcome is null && !test.NoResult)
                || (test.File != null && changed.Contains(test.File))
                || (Coverage.TryGetValue(test.Id, out var hits) && hits.Overlaps(changedPoints)))
            {
                result.Add(test.Id);
            }
        }

        return result;
    }

    /// <summary>Stores results + coverage of one test run. Returns the ids that ran.</summary>
    public List<string> ApplyRun(RunOutput run)
    {
        var ran = new List<string>();
        if (run.Results.Count == 0 && run.Error != null)
        {
            var affected = run.RequestedIds ?? TestsOfProject(run.Project).Select(t => t.Id).ToList();
            foreach (var id in affected)
            {
                if (!Tests.TryGetValue(id, out var test)) continue;
                test.Outcome = "error";
                test.Cases = new CaseCounts(0, 1, 0);
                test.Message = run.Error;
                test.Stack = null;
                test.DurationMs = null;
                ran.Add(id);
            }
            return ran;
        }

        foreach (var result in run.Results)
        {
            if (!Tests.TryGetValue(result.FullName, out var test))
            {
                var dot = result.FullName.LastIndexOf('.');
                test = new TestInfo
                {
                    Id = result.FullName,
                    Project = run.Project,
                    ClassName = dot > 0 ? result.FullName[..dot] : string.Empty,
                    MethodName = dot > 0 ? result.FullName[(dot + 1)..] : result.FullName,
                };
                Tests[test.Id] = test;
            }

            test.Outcome = result.Outcome;
            test.NoResult = false;
            test.HasRenamedCases |= result.Renamed;
            test.Cases = result.Cases;
            test.DurationMs = result.DurationMs;
            test.Message = result.Message;
            test.Stack = result.Stack;
            test.Output = result.Output;
            Coverage[test.Id] = run.Hits.TryGetValue(test.Id, out var hits) ? hits : new HashSet<int>();
            ran.Add(test.Id);
        }

        if (run.IsComplete)
        {
            var reported = new HashSet<string>(ran, StringComparer.Ordinal);
            var requested = run.RequestedIds ?? TestsOfProject(run.Project).Select(t => t.Id).ToList();
            foreach (var id in requested)
            {
                if (reported.Contains(id) || !Tests.TryGetValue(id, out var test)) continue;
                if (!test.Discovered)
                {
                    // Only known from an earlier result, and that name no longer exists.
                    Tests.Remove(id);
                    Coverage.Remove(id);
                    continue;
                }
                if (test.Outcome == null) test.NoResult = true;
                // It did execute code: keep that, to run it again when this code changes.
                if (run.Hits.TryGetValue(id, out var hits)) Coverage[id] = hits;
            }
        }

        return ran;
    }
}
