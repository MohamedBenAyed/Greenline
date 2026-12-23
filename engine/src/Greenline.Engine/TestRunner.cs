using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Greenline.Engine;

/// <param name="Cases">How many cases (parameters) of the test passed, failed or were skipped.</param>
/// <param name="Renamed">At least one case was reported under its own name.</param>
public sealed record TestResult(string FullName, string Outcome, double DurationMs, string? Message, string? Stack, string? Output, CaseCounts Cases, bool Renamed);

public sealed record RunOutput(
    string Project,
    IReadOnlyList<string>? RequestedIds,
    List<TestResult> Results,
    Dictionary<string, HashSet<int>> Hits,
    string? Error,
    bool IsComplete);

/// <summary>Builds the VSTest filter that runs a selection of tests.</summary>
public static class TestFilter
{
    /// <summary>Every test of the project is compared with every condition: beyond this, filtering costs more than it saves.</summary>
    private const int MaxConditions = 1000;

    /// <summary>
    /// One condition per test, or per class when there are too many tests. Null: run the whole project.
    /// A few more tests than requested can run, never fewer.
    /// </summary>
    public static string? Build(IReadOnlyCollection<TestInfo> tests, int maxLength = int.MaxValue)
    {
        // Renamed cases don't contain the method name, but always their class.
        return Join(tests.Select(t => t.NoResult || t.HasRenamedCases ? t.ClassName : t.Id), maxLength)
               ?? Join(tests.Select(t => t.ClassName), maxLength);
    }

    private static string? Join(IEnumerable<string> names, int maxLength)
    {
        var distinct = names.Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count > MaxConditions || distinct.Any(string.IsNullOrEmpty)) return null;
        // "~" (contains) also matches parameterized cases such as NUnit's Method(1,2).
        var filter = string.Join("|", distinct.Select(name => "FullyQualifiedName~" + Escape(name)));
        return filter.Length > maxLength ? null : filter;
    }

    private static string Escape(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '\\' or '(' or ')' or '&' or '|' or '=' or '!' or '~') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }
}

/// <summary>How a test project's tests are run.</summary>
public enum TestRunnerKind
{
    /// <summary>Classic VSTest: `dotnet test MyTests.dll` (Microsoft.NET.Test.Sdk + adapter).</summary>
    VSTest,

    /// <summary>Microsoft.Testing.Platform: the test project is an executable that runs its own tests.</summary>
    TestingPlatform,

    /// <summary>Neither: Greenline can't run it.</summary>
    Unsupported,
}

/// <summary>
/// Runs a test project with the coverage tracker injected (DOTNET_STARTUP_HOOKS), then reads TRX + hit files.
/// VSTest projects run through `dotnet test X.dll`; Microsoft.Testing.Platform projects run as `dotnet X.dll`.
/// </summary>
public sealed class TestRunner
{
    /// <summary>Windows accepts about 32,000 characters for a whole command line.</summary>
    private const int MaxCommandLineFilter = 24_000;

    /// <summary>Microsoft.Testing.Platform's exit code when no test matches the filter.</summary>
    private const int ZeroTestsRan = 8;

    private readonly EngineOptions _options;
    private readonly string _runsDirectory;
    private readonly string _runtimePath;

    /// <summary>Project → name of a renamed case → its method. Kept between runs: a case that fails in SetUp never enters its method.</summary>
    private readonly ConcurrentDictionary<string, Dictionary<string, string>> _caseNames = new(StringComparer.Ordinal);

    public TestRunner(EngineOptions options, string runsDirectory)
    {
        _options = options;
        _runsDirectory = runsDirectory;
        _runtimePath = Path.Combine(AppContext.BaseDirectory, Instrumenter.RuntimeAssemblyName + ".dll");
        if (!File.Exists(_runtimePath)) Log.Write($"WARNING: {_runtimePath} is missing, coverage will not work.");
    }

    /// <summary>Looks at the build output to decide how the project's tests can run.</summary>
    public static TestRunnerKind Detect(ProjectInfo project)
    {
        if (project.TargetPath == null) return TestRunnerKind.Unsupported;
        var dir = Path.GetDirectoryName(project.TargetPath)!;
        // VSTest first: it supports test filters for every framework.
        if (File.Exists(Path.Combine(dir, "testhost.dll"))) return TestRunnerKind.VSTest;
        if (File.Exists(Path.Combine(dir, "Microsoft.Testing.Platform.dll"))) return TestRunnerKind.TestingPlatform;
        return TestRunnerKind.Unsupported;
    }

    /// <summary>Microsoft.Testing.Platform needs the TRX extension for Greenline to read results.</summary>
    public static bool HasTrxReport(ProjectInfo project) =>
        project.TargetPath != null
        && File.Exists(Path.Combine(Path.GetDirectoryName(project.TargetPath)!, "Microsoft.Testing.Extensions.TrxReport.dll"));

    private static bool HasVSTestBridge(ProjectInfo project) =>
        project.TargetPath != null
        && File.Exists(Path.Combine(Path.GetDirectoryName(project.TargetPath)!, "Microsoft.Testing.Extensions.VSTestBridge.dll"));

    /// <param name="selection">The tests to run, null for all of them.</param>
    /// <param name="total">Number of tests in the project, for the output.</param>
    public async Task<RunOutput> RunAsync(ProjectInfo project, IReadOnlyList<TestInfo>? selection, int total, int pointCount, CancellationToken ct)
    {
        var runDirectory = Path.Combine(_runsDirectory, $"{project.Name}-{Guid.NewGuid():N}"[..Math.Min(project.Name.Length + 9, 60)]);
        var hitsDirectory = Path.Combine(runDirectory, "hits");
        Directory.CreateDirectory(hitsDirectory);

        try
        {
            var kind = Detect(project);
            var outputDirectory = Path.GetDirectoryName(project.TargetPath!)!;
            List<string> arguments;
            string workingDirectory;
            string? filter = null;

            if (kind == TestRunnerKind.TestingPlatform)
            {
                // `dotnet MyTests.dll`: the test app runs itself. VSTest-style --filter only works through the
                // VSTest bridge (MSTest, NUnit); other frameworks run the whole project.
                arguments = new List<string> { project.TargetPath!, "--results-directory", runDirectory, "--report-trx", "--report-trx-filename", "result.trx" };
                if (selection != null && HasVSTestBridge(project)) filter = TestFilter.Build(selection, MaxCommandLineFilter);
                if (filter != null) arguments.AddRange(new[] { "--filter", filter });
                workingDirectory = outputDirectory;
            }
            else
            {
                arguments = new List<string>
                {
                    "test", project.TargetPath!,
                    "--nologo",
                    "--logger", "trx;LogFileName=result.trx",
                    "--results-directory", runDirectory,
                };
                if (selection != null) filter = TestFilter.Build(selection);
                if (filter != null) arguments.AddRange(new[] { "--settings", WriteFilterSettings(runDirectory, filter) });
                // Run from a folder without global.json: a .NET 10 global.json can switch `dotnet test` to
                // Microsoft.Testing.Platform mode, where `dotnet test X.dll` is not accepted.
                workingDirectory = runDirectory;
            }

            var existingHooks = Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS");
            var environment = new Dictionary<string, string>
            {
                ["DOTNET_STARTUP_HOOKS"] = string.IsNullOrEmpty(existingHooks) ? _runtimePath : _runtimePath + Path.PathSeparator + existingHooks,
                ["GREENLINE_HITS_DIR"] = hitsDirectory,
                ["GREENLINE_POINT_COUNT"] = Math.Max(pointCount, 1).ToString(CultureInfo.InvariantCulture),
            };

            var scope = selection == null ? $"all {total}"
                : filter != null ? $"{selection.Count} of {total}"
                : $"all {total} ({selection.Count} needed, but they can't be selected)";
            Log.Write($"Running {scope} test(s) of {project.Name} ({kind})");
            var process = await ProcessRunner.RunAsync(_options.DotnetPath, arguments, workingDirectory, environment, ct);

            var trx = Path.Combine(runDirectory, "result.trx");
            if (!File.Exists(trx))
            {
                trx = Directory.EnumerateFiles(runDirectory, "*.trx", SearchOption.AllDirectories).FirstOrDefault() ?? trx;
            }

            var hasTrx = File.Exists(trx);
            var caseNames = _caseNames.GetOrAdd(project.Name, _ => new Dictionary<string, string>(StringComparer.Ordinal));
            ReadCaseNames(hitsDirectory, caseNames);
            var results = hasTrx ? TrxParser.Parse(trx, caseNames) : new List<TestResult>();
            var hits = ReadHits(hitsDirectory);
            var trackerLoaded = Directory.EnumerateFiles(hitsDirectory, "loaded-*.txt").Any();
            Log.Write($"{project.Name}: {results.Count} result(s), coverage for {hits.Count} test(s)"
                      + (trackerLoaded ? string.Empty : " — WARNING: tracker was not loaded in the test host (startup hook / instrumentation)"));
            string? error = null;
            // Not an error for tests that never gave a result (the framework leaves them out, such as NUnit's [Explicit]),
            // or that are only known from an earlier result (they may no longer exist).
            var nothingMatched = process.ExitCode is (0 or ZeroTestsRan)
                                 && selection != null && selection.All(t => t.Outcome is null or "skipped" || !t.Discovered);
            if (results.Count == 0 && !nothingMatched)
            {
                error = process.ExitCode == 0
                    ? "No test result produced."
                    : $"The test run exited with code {process.ExitCode}:\n{ProcessRunner.Tail(process.Output, 40)}";
                Log.Write($"{project.Name}: {error}");
            }

            return new RunOutput(project.Name, selection?.Select(t => t.Id).ToList(), results, hits, error,
                IsComplete: error == null && (!hasTrx || !TrxParser.HasRunError(trx)));
        }
        finally
        {
            try { Directory.Delete(runDirectory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
        }
    }

    /// <summary>In a file rather than on the command line, whose length is limited: large projects have thousands of tests.</summary>
    private static string WriteFilterSettings(string directory, string filter)
    {
        var path = Path.Combine(directory, "greenline.runsettings");
        new XDocument(new XElement("RunSettings", new XElement("RunConfiguration", new XElement("TestCaseFilter", filter)))).Save(path);
        return path;
    }

    private static void ReadCaseNames(string directory, Dictionary<string, string> caseNames)
    {
        foreach (var line in Directory.EnumerateFiles(directory, "names-*.txt").SelectMany(File.ReadLines))
        {
            var tab = line.IndexOf('\t');
            if (tab <= 0) continue;
            try
            {
                caseNames[Encoding.UTF8.GetString(Convert.FromBase64String(line[(tab + 1)..]))] = line[..tab];
            }
            catch (FormatException)
            {
                // The test host was stopped while writing this line.
            }
        }
    }

    private static Dictionary<string, HashSet<int>> ReadHits(string directory)
    {
        var hits = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(directory, "hits-*.txt"))
        {
            foreach (var line in File.ReadLines(file))
            {
                var tab = line.IndexOf('\t');
                if (tab <= 0) continue; // empty test id = code executed outside any test
                var testId = line[..tab];
                if (!hits.TryGetValue(testId, out var set)) hits[testId] = set = new HashSet<int>();
                foreach (var part in line[(tab + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) set.Add(id);
                }
            }
        }
        return hits;
    }
}

public static class TrxParser
{
    private static readonly XNamespace Ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    /// <summary>The run itself had an error, such as a crash of the test host: some tests may be missing from the results.</summary>
    public static bool HasRunError(string path)
    {
        var document = XDocument.Load(path);
        return document.Descendants(Ns + "ResultSummary").Any(s => (string?)s.Attribute("outcome") is "Aborted" or "Error")
               || document.Descendants(Ns + "RunInfo").Any(i => (string?)i.Attribute("outcome") == "Error");
    }

    /// <summary>One result per test method: its cases are grouped.</summary>
    /// <param name="caseNames">Full name of a renamed case → id of its method.</param>
    public static List<TestResult> Parse(string path, IReadOnlyDictionary<string, string> caseNames)
    {
        var document = XDocument.Load(path);
        var definitions = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var unitTest in document.Descendants(Ns + "UnitTest"))
        {
            var id = (string?)unitTest.Attribute("id");
            var method = unitTest.Element(Ns + "TestMethod");
            if (id != null && method != null) definitions[id] = method;
        }

        var grouped = new Dictionary<string, List<(string Outcome, double Duration, string? Message, string? Stack, string? Output, bool Renamed)>>(StringComparer.Ordinal);
        // Only top-level results: data-driven inner results are aggregated in their parent.
        foreach (var result in document.Descendants(Ns + "UnitTestResult").Where(r => r.Parent?.Name.LocalName != "InnerResults"))
        {
            var testId = (string?)result.Attribute("testId");
            string fullName;
            var prefix = string.Empty;
            if (testId != null && definitions.TryGetValue(testId, out var method))
            {
                var className = ((string?)method.Attribute("className") ?? string.Empty).Split(',')[0].Trim();
                var name = (string?)method.Attribute("name") ?? (string?)result.Attribute("testName") ?? "?";
                // Some adapters already put the full name in "name".
                prefix = className.Length > 0 ? className + "." : string.Empty;
                fullName = name.StartsWith(prefix, StringComparison.Ordinal) ? name : prefix + name;
            }
            else
            {
                fullName = (string?)result.Attribute("testName") ?? "?";
            }

            // Before removing the arguments: a chosen name can contain parentheses.
            string? caseName = null;
            if (caseNames.TryGetValue(fullName, out var testMethod))
            {
                caseName = fullName[prefix.Length..];
                fullName = testMethod;
            }
            else
            {
                var paren = fullName.IndexOf('(', Math.Min(prefix.Length, fullName.Length));
                if (paren > 0) fullName = fullName[..paren];
            }

            var outcome = ((string?)result.Attribute("outcome") ?? string.Empty) switch
            {
                "Passed" => "passed",
                "Failed" or "Error" or "Timeout" or "Aborted" => "failed",
                _ => "skipped",
            };

            var duration = TimeSpan.TryParse((string?)result.Attribute("duration"), CultureInfo.InvariantCulture, out var span)
                ? span.TotalMilliseconds
                : 0;
            var output = result.Element(Ns + "Output");
            var errorInfo = output?.Element(Ns + "ErrorInfo");
            var message = errorInfo?.Element(Ns + "Message")?.Value;
            // The method name alone would not tell which case failed.
            if (caseName != null && !string.IsNullOrWhiteSpace(message)) message = $"[{caseName}] {message.TrimStart()}";
            var stack = errorInfo?.Element(Ns + "StackTrace")?.Value;
            var stdout = output?.Element(Ns + "StdOut")?.Value;

            if (!grouped.TryGetValue(fullName, out var list)) grouped[fullName] = list = new();
            list.Add((outcome, duration, message, stack, stdout, caseName != null));
        }

        return grouped.Select(g =>
        {
            var outcome = g.Value.Any(r => r.Outcome == "failed") ? "failed"
                : g.Value.Any(r => r.Outcome == "passed") ? "passed"
                : "skipped";
            var failures = g.Value.Where(r => r.Outcome == "failed").ToList();
            var message = failures.Count == 0 ? null : string.Join("\n---\n", failures.Select(f => f.Message).Where(m => !string.IsNullOrWhiteSpace(m)));
            var stack = failures.Select(f => f.Stack).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            var stdout = string.Join("\n", g.Value.Select(r => r.Output).Where(o => !string.IsNullOrWhiteSpace(o)));
            return new TestResult(g.Key, outcome, g.Value.Sum(r => r.Duration), message, stack, stdout.Length == 0 ? null : stdout,
                new CaseCounts(g.Value.Count(r => r.Outcome == "passed"), failures.Count, g.Value.Count(r => r.Outcome == "skipped")),
                g.Value.Any(r => r.Renamed));
        }).ToList();
    }
}
