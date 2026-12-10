using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Greenline.Engine;

public sealed record TestResult(string FullName, string Outcome, double DurationMs, string? Message, string? Stack, string? Output);

public sealed record RunOutput(
    string Project,
    IReadOnlyList<string>? RequestedIds,
    List<TestResult> Results,
    Dictionary<string, HashSet<int>> Hits,
    string? Error);

/// <summary>Runs `dotnet test &lt;instrumented.dll&gt;` with the tracker injected, then reads TRX + hit files.</summary>
public sealed class TestRunner
{
    private readonly EngineOptions _options;
    private readonly string _runsDirectory;
    private readonly string _runtimePath;

    public TestRunner(EngineOptions options, string runsDirectory)
    {
        _options = options;
        _runsDirectory = runsDirectory;
        _runtimePath = Path.Combine(AppContext.BaseDirectory, Instrumenter.RuntimeAssemblyName + ".dll");
        if (!File.Exists(_runtimePath)) Log.Write($"WARNING: {_runtimePath} is missing, coverage will not work.");
    }

    public async Task<RunOutput> RunAsync(ProjectInfo project, IReadOnlyList<string>? testIds, int pointCount, CancellationToken ct)
    {
        var runDirectory = Path.Combine(_runsDirectory, $"{project.Name}-{Guid.NewGuid():N}"[..Math.Min(project.Name.Length + 9, 60)]);
        var hitsDirectory = Path.Combine(runDirectory, "hits");
        Directory.CreateDirectory(hitsDirectory);

        try
        {
            var arguments = new List<string>
            {
                "test", project.TargetPath!,
                "--nologo",
                "--logger", "trx;LogFileName=result.trx",
                "--results-directory", runDirectory,
            };

            var filter = testIds == null ? null : BuildFilter(testIds);
            if (filter != null)
            {
                arguments.Add("--filter");
                arguments.Add(filter);
            }

            var existingHooks = Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS");
            var environment = new Dictionary<string, string>
            {
                ["DOTNET_STARTUP_HOOKS"] = string.IsNullOrEmpty(existingHooks) ? _runtimePath : _runtimePath + Path.PathSeparator + existingHooks,
                ["GREENLINE_HITS_DIR"] = hitsDirectory,
                ["GREENLINE_POINT_COUNT"] = Math.Max(pointCount, 1).ToString(CultureInfo.InvariantCulture),
            };

            Log.Write($"Running {(testIds == null ? "all" : testIds.Count.ToString(CultureInfo.InvariantCulture))} test(s) of {project.Name}");
            var process = await ProcessRunner.RunAsync(_options.DotnetPath, arguments,
                Path.GetDirectoryName(project.TargetPath!)!, environment, ct);

            var trx = Path.Combine(runDirectory, "result.trx");
            if (!File.Exists(trx))
            {
                trx = Directory.EnumerateFiles(runDirectory, "*.trx", SearchOption.AllDirectories).FirstOrDefault() ?? trx;
            }

            var results = File.Exists(trx) ? TrxParser.Parse(trx) : new List<TestResult>();
            var hits = ReadHits(hitsDirectory);
            var trackerLoaded = Directory.EnumerateFiles(hitsDirectory, "loaded-*.txt").Any();
            Log.Write($"{project.Name}: {results.Count} result(s), coverage for {hits.Count} test(s)"
                      + (trackerLoaded ? string.Empty : " — WARNING: tracker was not loaded in the test host (startup hook / instrumentation)"));
            string? error = null;
            if (results.Count == 0)
            {
                error = process.ExitCode == 0
                    ? "No test result produced."
                    : $"dotnet test exited with code {process.ExitCode}:\n{ProcessRunner.Tail(process.Output, 40)}";
                Log.Write($"{project.Name}: {error}");
            }

            return new RunOutput(project.Name, testIds, results, hits, error);
        }
        finally
        {
            try { Directory.Delete(runDirectory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
        }
    }

    private static string? BuildFilter(IReadOnlyList<string> ids)
    {
        // "~" (contains) also matches parameterized cases such as NUnit's Method(1,2).
        var filter = string.Join("|", ids.Select(id => "FullyQualifiedName~" + Escape(id)));
        return filter.Length > 6000 ? null : filter; // too long for a command line → run the whole project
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

    public static List<TestResult> Parse(string path)
    {
        var document = XDocument.Load(path);
        var definitions = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var unitTest in document.Descendants(Ns + "UnitTest"))
        {
            var id = (string?)unitTest.Attribute("id");
            var method = unitTest.Element(Ns + "TestMethod");
            if (id != null && method != null) definitions[id] = method;
        }

        var grouped = new Dictionary<string, List<(string Outcome, double Duration, string? Message, string? Stack, string? Output)>>(StringComparer.Ordinal);
        // Only top-level results: data-driven inner results are aggregated in their parent.
        foreach (var result in document.Descendants(Ns + "UnitTestResult").Where(r => r.Parent?.Name.LocalName != "InnerResults"))
        {
            var testId = (string?)result.Attribute("testId");
            string fullName;
            if (testId != null && definitions.TryGetValue(testId, out var method))
            {
                var className = ((string?)method.Attribute("className") ?? string.Empty).Split(',')[0].Trim();
                var name = (string?)method.Attribute("name") ?? (string?)result.Attribute("testName") ?? "?";
                var paren = name.IndexOf('(');
                if (paren > 0) name = name[..paren];
                // Some adapters already put the full name in "name".
                fullName = className.Length > 0 && !name.StartsWith(className + ".", StringComparison.Ordinal)
                    ? className + "." + name
                    : name;
            }
            else
            {
                fullName = (string?)result.Attribute("testName") ?? "?";
                var paren = fullName.IndexOf('(');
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
            var stack = errorInfo?.Element(Ns + "StackTrace")?.Value;
            var stdout = output?.Element(Ns + "StdOut")?.Value;

            if (!grouped.TryGetValue(fullName, out var list)) grouped[fullName] = list = new();
            list.Add((outcome, duration, message, stack, stdout));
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
            return new TestResult(g.Key, outcome, g.Value.Sum(r => r.Duration), message, stack, stdout.Length == 0 ? null : stdout);
        }).ToList();
    }
}
