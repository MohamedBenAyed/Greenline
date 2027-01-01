using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Greenline.Engine;

/// <summary>Writes JSON-line events to the extension (stdout).</summary>
public sealed class Protocol
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly StreamWriter _out;
    private readonly object _lock = new();

    public Protocol(Stream stdout)
    {
        _out = new StreamWriter(stdout, new UTF8Encoding(false)) { AutoFlush = true };
    }

    public void Send(object message)
    {
        var json = JsonSerializer.Serialize(message, message.GetType(), Options);
        lock (_lock)
        {
            _out.Write(json + "\n");
        }
    }

    /// <param name="code">For errors the extension can help with (see <see cref="ShadowRootException"/>).</param>
    public void Status(string state, string? message = null, string? code = null) => Send(new { type = "status", state, message, code });

    /// <summary>A line for the user's "Greenline" output channel (sent once, not also to stderr).</summary>
    public void Log(string message) => Send(new { type = "log", message = $"[{DateTime.Now:HH:mm:ss}] {message}" });
}

/// <summary>Diagnostics to stderr.</summary>
public static class Log
{
    private static StreamWriter? _err;
    private static readonly object Lock = new();

    public static void Initialize(Stream stderr) =>
        _err = new StreamWriter(stderr, new UTF8Encoding(false)) { AutoFlush = true };

    public static void Write(string message)
    {
        lock (Lock)
        {
            (_err ?? (TextWriter)Console.Error).Write($"[{DateTime.Now:HH:mm:ss}] {message}\n");
        }
    }
}

public sealed record EngineOptions(
    string WorkspaceRoot,
    string? Solution,
    bool AutoRun,
    bool ImpactedOnly,
    int MaxParallel,
    int DebounceMs,
    string DotnetPath,
    string? ShadowRoot)
{
    public static EngineOptions FromJson(JsonElement root)
    {
        string? Str(string name) =>
            root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString())
                ? e.GetString()
                : null;

        bool Bool(string name, bool fallback) =>
            root.TryGetProperty(name, out var e) && e.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? e.GetBoolean()
                : fallback;

        int Int(string name, int fallback) =>
            root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var v)
                ? v
                : fallback;

        var workspace = Str("workspace") ?? throw new InvalidOperationException("init: 'workspace' is required");
        return new EngineOptions(
            Path.GetFullPath(workspace),
            Str("solution"),
            Bool("autoRun", true),
            Bool("impactedOnly", true),
            Math.Clamp(Int("maxParallel", 2), 1, 16),
            Math.Clamp(Int("debounceMs", 600), 100, 10_000),
            Str("dotnetPath") ?? "dotnet",
            Str("shadowRoot"));
    }

    /// <summary>greenline.shadowRoot is not set: the folder is in the temp directory and only Greenline uses it.</summary>
    public bool UsesDefaultShadowRoot => ShadowRoot == null;

    public string ResolveShadowRoot()
    {
        if (ShadowRoot != null) return Path.GetFullPath(ShadowRoot);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(WorkspaceRoot.ToLowerInvariant())))[..12];
        var name = new string(Path.GetFileName(Path.TrimEndingDirectorySeparator(WorkspaceRoot)).Where(char.IsLetterOrDigit).Take(24).ToArray());
        return Path.Combine(Path.GetTempPath(), "greenline", $"{name}-{hash}");
    }
}

public static class Paths
{
    public static readonly bool IsWindows = OperatingSystem.IsWindows();
    public static StringComparer Comparer => IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    public static StringComparison Comparison => IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static string Normalize(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    /// <summary>
    /// Full path with every symbolic link resolved (like realpath). On macOS the temp folder
    /// /var/folders/… is really /private/var/folders/…, and the compiler writes the resolved form
    /// into the PDBs: Greenline must use the same form or no source file matches.
    /// </summary>
    public static string RealPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (IsWindows) return full;

        var root = Path.GetPathRoot(full) ?? "/";
        var current = root;
        foreach (var part in full[root.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Combine(current, part);
            try
            {
                FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
                if (info.Exists && info.LinkTarget != null)
                {
                    var target = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (target != null) next = Path.GetFullPath(target.FullName);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep the path as written.
            }
            current = next;
        }
        return current;
    }

    private static readonly HashSet<string> CodeExtensions = new(StringComparer.OrdinalIgnoreCase) { ".cs", ".fs", ".vb" };

    private static readonly HashSet<string> ProjectExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".csproj", ".fsproj", ".vbproj", ".props", ".targets", ".sln", ".slnx", ".slnf",
    };

    private static readonly HashSet<string> OtherBuildExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".config", ".resx", ".razor", ".cshtml", ".xaml", ".axaml", ".editorconfig", ".globalconfig", ".snk",
    };

    /// <summary>Source code: impact analysis can work at file level.</summary>
    public static bool IsCode(string path) => CodeExtensions.Contains(Path.GetExtension(path));

    /// <summary>Project structure changed: re-read projects, run everything.</summary>
    public static bool IsProjectFile(string path) => ProjectExtensions.Contains(Path.GetExtension(path));

    private static readonly HashSet<string> RestoreFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "nuget.config", "global.json", "packages.lock.json", "packages.config",
    };

    /// <summary>Can change the result of the NuGet restore: packages, project references, target frameworks, SDK.</summary>
    public static bool IsRestoreRelevant(string path) => IsProjectFile(path) || RestoreFiles.Contains(Path.GetFileName(path));

    /// <summary>Anything that can change the build output.</summary>
    public static bool IsBuildRelevant(string path) =>
        IsCode(path) || IsProjectFile(path) || OtherBuildExtensions.Contains(Path.GetExtension(path))
        || Path.GetFileName(path).Equals(".editorconfig", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Maps shadow-copy paths back to the user's workspace.</summary>
public sealed class PathMapper
{
    private readonly string _shadow;
    private readonly string _workspace;

    public PathMapper(string shadowRoot, string workspaceRoot)
    {
        _shadow = Path.TrimEndingDirectorySeparator(Path.GetFullPath(shadowRoot));
        _workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
    }

    public string ToWorkspace(string path)
    {
        if (path.StartsWith(_shadow, Paths.Comparison)
            && (path.Length == _shadow.Length || path[_shadow.Length] is '/' or '\\'))
        {
            return _workspace + path[_shadow.Length..];
        }
        return path;
    }

    public string MapText(string text) => text.Replace(_shadow, _workspace, Paths.Comparison);
}

public sealed record ProcessResult(int ExitCode, string Output);

public static class ProcessRunner
{
    public static async Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        IDictionary<string, string>? environment,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments) psi.ArgumentList.Add(argument);
        psi.Environment["DOTNET_NOLOGO"] = "1";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        if (environment != null)
        {
            foreach (var (key, value) in environment) psi.Environment[key] = value;
        }

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var output = new StringBuilder();
        var outputLock = new object();
        var stdoutDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderrDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) { stdoutDone.TrySetResult(); return; }
            lock (outputLock) output.AppendLine(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) { stderrDone.TrySetResult(); return; }
            lock (outputLock) output.AppendLine(e.Data);
        };
        process.Exited += (_, _) => exited.TrySetResult();

        if (!process.Start()) throw new InvalidOperationException($"Could not start {fileName}");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using (ct.Register(() =>
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch
            {
                // already gone
            }
        }))
        {
            await exited.Task.ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();

        // Child processes (MSBuild nodes, compiler server) may keep the pipes open: don't wait forever.
        await Task.WhenAny(Task.WhenAll(stdoutDone.Task, stderrDone.Task), Task.Delay(1500)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        string text;
        lock (outputLock) text = output.ToString();
        return new ProcessResult(process.ExitCode, text);
    }

    public static string Tail(string text, int lines)
    {
        var all = text.Split('\n');
        return string.Join('\n', all.Skip(Math.Max(0, all.Length - lines)));
    }
}
