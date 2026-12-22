using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Xunit.Abstractions;

// Each test builds a whole solution: run them one at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Greenline.E2E;

public static class Repo
{
    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "tests", "fixtures")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("Could not find the repository root (tests/fixtures).");
    }

    public static string EnginePath()
    {
        var path = Environment.GetEnvironmentVariable("GREENLINE_ENGINE");
        if (string.IsNullOrEmpty(path)) path = Path.Combine(Root, "extension", "engine", "Greenline.Engine.dll");
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"Engine not found at {path}. Run build.sh / build.ps1 first (or set GREENLINE_ENGINE).");
        }
        return path;
    }
}

/// <summary>A disposable copy of a fixture solution, so tests can edit files.</summary>
public sealed class FixtureWorkspace : IDisposable
{
    private FixtureWorkspace(string path) => Path = path;

    public string Path { get; }

    public static FixtureWorkspace Create(string fixtureName)
    {
        var source = System.IO.Path.Combine(Repo.Root, "tests", "fixtures", fixtureName);
        var target = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "greenline-e2e", $"{fixtureName}-{Guid.NewGuid():N}"[..(fixtureName.Length + 9)]);
        Copy(source, target);
        return new FixtureWorkspace(target);
    }

    private static void Copy(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source)) System.IO.File.Copy(file, System.IO.Path.Combine(target, System.IO.Path.GetFileName(file)));
        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            var name = System.IO.Path.GetFileName(dir);
            if (name is "bin" or "obj") continue;
            Copy(dir, System.IO.Path.Combine(target, name));
        }
    }

    public string File(string relativePath) => System.IO.Path.Combine(Path, relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));

    /// <summary>1-based line of the "// @marker" comment in a fixture file.</summary>
    public int LineOf(string relativePath, string marker)
    {
        var lines = System.IO.File.ReadAllLines(File(relativePath));
        var pattern = new Regex("@" + Regex.Escape(marker) + @"(?![\w-])");
        for (var i = 0; i < lines.Length; i++)
        {
            if (pattern.IsMatch(lines[i])) return i + 1;
        }
        throw new InvalidOperationException($"Marker @{marker} not found in {relativePath}");
    }

    /// <summary>Edits a file and gives it a newer timestamp so the engine sees the change.</summary>
    public void Edit(string relativePath, Func<string, string> change)
    {
        var path = File(relativePath);
        var before = System.IO.File.GetLastWriteTimeUtc(path);
        System.IO.File.WriteAllText(path, change(System.IO.File.ReadAllText(path)));
        System.IO.File.SetLastWriteTimeUtc(path, before.AddSeconds(5));
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
    }
}

/// <summary>Runs the real engine process and talks to it with the JSON-lines protocol, like the extension does.</summary>
public sealed class EngineSession : IDisposable
{
    public static readonly TimeSpan FirstRunTimeout = TimeSpan.FromMinutes(6);
    public static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(3);

    private readonly Process _process;
    private readonly Channel<JsonElement> _messages = Channel.CreateUnbounded<JsonElement>();
    private readonly StringBuilder _log = new();
    private readonly object _logLock = new();
    private readonly ITestOutputHelper _output;

    private EngineSession(Process process, string shadowRoot, ITestOutputHelper output)
    {
        _process = process;
        ShadowRoot = shadowRoot;
        _output = output;
    }

    public string ShadowRoot { get; }

    public static EngineSession Start(FixtureWorkspace workspace, ITestOutputHelper output, bool impactedOnly = true)
    {
        var root = Path.Combine(Path.GetTempPath(), "greenline-e2e-shadow", Guid.NewGuid().ToString("N")[..12]);
        return Start(workspace, output, root, tempDirectory: null, impactedOnly);
    }

    /// <summary>With a chosen shadow copy folder, or null to let the engine create its default one in <paramref name="tempDirectory"/>.</summary>
    public static EngineSession Start(FixtureWorkspace workspace, ITestOutputHelper output, string? shadowRoot, string? tempDirectory, bool impactedOnly = true)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add(Repo.EnginePath());

        // This test runs inside `dotnet test`: don't leak MSBuild/VSTest variables into the engine's own builds.
        foreach (var key in psi.Environment.Keys.ToList())
        {
            if (key.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("VSTEST", StringComparison.OrdinalIgnoreCase)
                || key.Equals("DOTNET_STARTUP_HOOKS", StringComparison.OrdinalIgnoreCase))
            {
                psi.Environment.Remove(key);
            }
        }

        if (tempDirectory != null)
        {
            foreach (var key in new[] { "TMP", "TEMP", "TMPDIR" }) psi.Environment[key] = tempDirectory;
        }

        var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the engine");
        var session = new EngineSession(process, shadowRoot ?? tempDirectory ?? throw new ArgumentNullException(nameof(tempDirectory)), output);
        session.StartReaders();
        session.Send(new
        {
            type = "init",
            workspace = workspace.Path,
            autoRun = true,
            impactedOnly,
            maxParallel = 2,
            debounceMs = 200,
            dotnetPath = "dotnet",
            shadowRoot,
        });
        return session;
    }

    private void StartReaders()
    {
        _ = Task.Run(async () =>
        {
            string? line;
            while ((line = await _process.StandardOutput.ReadLineAsync()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var message = doc.RootElement.Clone();
                    var type = message.GetProperty("type").GetString();
                    if (type == "log") AppendLog(message.GetProperty("message").GetString() ?? string.Empty);
                    else if (type == "status") AppendLog($"[status] {message.GetProperty("state").GetString()} {Text(message, "message")}");
                    else if (type == "buildFailed") AppendLog($"[buildFailed] {Text(message, "output")}");
                    await _messages.Writer.WriteAsync(message);
                }
                catch (JsonException)
                {
                    AppendLog("[stdout] " + line);
                }
            }
            _messages.Writer.TryComplete();
        });

        _ = Task.Run(async () =>
        {
            string? line;
            while ((line = await _process.StandardError.ReadLineAsync()) != null) AppendLog("[engine] " + line);
        });
    }

    private void AppendLog(string line)
    {
        lock (_logLock) _log.AppendLine(line);
    }

    public string Log
    {
        get { lock (_logLock) return _log.ToString(); }
    }

    public void Send(object message)
    {
        _process.StandardInput.WriteLine(JsonSerializer.Serialize(message));
        _process.StandardInput.Flush();
    }

    public async Task<JsonElement> WaitForAsync(string description, Func<JsonElement, bool> predicate, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            while (true)
            {
                var message = await _messages.Reader.ReadAsync(cts.Token);
                if (predicate(message)) return message;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException)
        {
            var reason = ex is ChannelClosedException ? "the engine exited" : $"no answer after {timeout.TotalSeconds:0}s";
            throw new Xunit.Sdk.XunitException($"Waiting for {description}: {reason}.\n---- engine log ----\n{Tail(Log, 150)}");
        }
    }

    /// <summary>Waits for the "state" message that ends a test run.</summary>
    public async Task<EngineState> WaitForRunAsync(TimeSpan timeout) =>
        new(await WaitForAsync("a completed test run", m => Type(m) == "state" && m.GetProperty("ranIds").GetArrayLength() > 0, timeout));

    /// <summary>Waits for a "problem" message with this code (setup issue shown to the user).</summary>
    public Task<JsonElement> WaitForProblemAsync(string code, TimeSpan timeout) =>
        WaitForAsync($"problem '{code}'", m => Type(m) == "problem" && m.GetProperty("code").GetString() == code, timeout);

    public static string? Type(JsonElement message) => message.GetProperty("type").GetString();

    private static string Text(JsonElement message, string property) =>
        message.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private static string Tail(string text, int lines)
    {
        var all = text.Split('\n');
        return string.Join('\n', all.Skip(Math.Max(0, all.Length - lines)));
    }

    public void Dispose()
    {
        try
        {
            Send(new { type = "shutdown" });
            if (!_process.WaitForExit(10_000)) _process.Kill(entireProcessTree: true);
        }
        catch
        {
            // already gone
        }

        _output.WriteLine(Log);
        try { Directory.Delete(ShadowRoot, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* MSBuild nodes may still hold files */ }
        _process.Dispose();
    }
}

public static class Expect
{
    /// <summary>Same items, any order.</summary>
    public static void Exactly(IEnumerable<string> actual, params string[] expected)
    {
        var actualSet = actual.ToHashSet();
        if (!actualSet.SetEquals(expected))
        {
            throw new Xunit.Sdk.XunitException(
                $"Expected [{string.Join(", ", expected.Order())}]\n     got [{string.Join(", ", actualSet.Order())}]");
        }
    }
}

/// <summary>Parsed "state" message.</summary>
public sealed class EngineState
{
    public EngineState(JsonElement message)
    {
        Message = message;
        RanIds = message.GetProperty("ranIds").EnumerateArray().Select(e => e.GetString()!).ToHashSet();
        foreach (var test in message.GetProperty("tests").EnumerateArray())
        {
            var id = test.GetProperty("id").GetString()!;
            Outcomes[id] = test.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null;
        }

        var coverage = message.GetProperty("coverage");
        var testIds = coverage.GetProperty("testIds").EnumerateArray().Select(e => e.GetString()!).ToArray();
        foreach (var file in coverage.GetProperty("files").EnumerateArray())
        {
            var path = file.GetProperty("path").GetString()!;
            var lines = new Dictionary<int, HashSet<string>>();
            foreach (var entry in file.GetProperty("covered").EnumerateArray())
            {
                var line = entry[0].GetInt32();
                lines[line] = entry[1].EnumerateArray().Select(i => testIds[i.GetInt32()]).ToHashSet();
            }
            Covered[path] = lines;
            Uncovered[path] = file.GetProperty("uncovered").EnumerateArray().Select(e => e.GetInt32()).ToHashSet();
        }
    }

    public JsonElement Message { get; }
    public HashSet<string> RanIds { get; }
    public Dictionary<string, string?> Outcomes { get; } = new();
    public Dictionary<string, Dictionary<int, HashSet<string>>> Covered { get; } = new();
    public Dictionary<string, HashSet<int>> Uncovered { get; } = new();

    public IEnumerable<string> CoveragePaths => Covered.Keys.Union(Uncovered.Keys);

    private string ResolvePath(string relativePath)
    {
        var suffix = relativePath.Replace('\\', '/');
        var match = CoveragePaths.FirstOrDefault(p => p.Replace('\\', '/').EndsWith("/" + suffix, StringComparison.OrdinalIgnoreCase));
        return match ?? throw new Xunit.Sdk.XunitException(
            $"No coverage reported for {relativePath}. Files with coverage:\n  " + string.Join("\n  ", CoveragePaths));
    }

    /// <summary>Tests that executed this line (empty if none).</summary>
    public HashSet<string> TestsCovering(string relativePath, int line) =>
        Covered[ResolvePath(relativePath)].TryGetValue(line, out var tests) ? tests : new HashSet<string>();

    public bool IsUncovered(string relativePath, int line) => Uncovered[ResolvePath(relativePath)].Contains(line);

    public string? OutcomeOf(string testId) =>
        Outcomes.TryGetValue(testId, out var outcome)
            ? outcome
            : throw new Xunit.Sdk.XunitException($"Test {testId} not reported. Tests: {string.Join(", ", Outcomes.Keys)}");
}
