using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Greenline.Engine;

public static class FileWalker
{
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".vs", ".vscode", ".idea", "node_modules", "TestResults", ".greenline", "artifacts",
    };

    public static IEnumerable<string> EnumerateFiles(string root, string searchPattern = "*")
    {
        if (!Directory.Exists(root)) yield break;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            IEnumerable<string> files, subDirs;
            try
            {
                files = Directory.EnumerateFiles(dir, searchPattern).ToList();
                subDirs = Directory.EnumerateDirectories(dir).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files) yield return file;
            foreach (var sub in subDirs)
            {
                if (ExcludedDirectories.Contains(Path.GetFileName(sub))) continue;
                try
                {
                    if (new DirectoryInfo(sub).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                }
                catch (IOException)
                {
                    continue;
                }
                pending.Push(sub);
            }
        }
    }
}

/// <summary>The shadow copy folder can't be used. <see cref="Code"/> tells the extension which action to offer.</summary>
public sealed class ShadowRootException(string code, string message) : InvalidOperationException(message)
{
    /// <summary>A folder chosen by the user, with files Greenline did not create: never deleted.</summary>
    public const string NotOwned = "shadowNotOwned";

    /// <summary>Greenline's own location, but the marker is gone (partial delete): can be deleted if the user agrees.</summary>
    public const string Unmarked = "shadowUnmarked";

    /// <summary>Some files could not be deleted. The marker is still there, so cleaning again works.</summary>
    public const string InUse = "shadowInUse";

    public string Code { get; } = code;
}

/// <summary>
/// Protects the shadow copy folder: Greenline only ever writes into, or deletes, a folder it created itself
/// (marked with <see cref="MarkerFileName"/>), never a drive root and never a folder overlapping the workspace.
/// On Linux/macOS the folder is created readable by the current user only.
/// </summary>
public static class ShadowRootGuard
{
    public const string MarkerFileName = ".greenline-shadow";

    private const int DeleteAttempts = 10;
    private static readonly TimeSpan DeleteRetryDelay = TimeSpan.FromMilliseconds(500);

    /// <param name="isDefaultLocation">The folder was computed by Greenline, not chosen with greenline.shadowRoot.</param>
    public static void Prepare(string shadowRoot, string workspaceRoot, bool isDefaultLocation)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(shadowRoot));
        var workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));

        if (string.Equals(Path.GetPathRoot(root), root, Paths.Comparison) || IsSameOrInside(root, workspace) || IsSameOrInside(workspace, root))
        {
            throw new InvalidOperationException(
                $"Refusing to use '{root}' as shadow copy folder: it is a drive root or overlaps the workspace.");
        }

        if (Directory.Exists(root) && !IsOwned(root) && Directory.EnumerateFileSystemEntries(root).Any())
        {
            throw isDefaultLocation
                ? new ShadowRootException(ShadowRootException.Unmarked,
                    $"The shadow copy folder '{root}' was only partly deleted, so Greenline can't use it. " +
                    "It is reserved for Greenline's copy of your workspace: delete it to start again. Your own files are not affected.")
                : new ShadowRootException(ShadowRootException.NotOwned,
                    $"Refusing to use '{root}' as shadow copy folder: it is not empty and was not created by Greenline. " +
                    "Set greenline.shadowRoot to an empty or new folder.");
        }

        EnsureMarked(root);
    }

    /// <summary>
    /// Creates the folder and its marker if they are missing. Only for a folder already accepted by <see cref="Prepare"/>:
    /// the user can delete it while the engine runs, and it must not come back without its marker.
    /// </summary>
    public static void EnsureMarked(string root)
    {
        if (!Directory.Exists(root))
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(root);
            else Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        if (!IsOwned(root))
        {
            File.WriteAllText(MarkerPath(root), "Created by the Greenline VS Code extension (shadow copy). Safe to delete.");
        }
    }

    public static bool IsOwned(string root) => File.Exists(MarkerPath(root));

    /// <summary>
    /// Deletes the whole shadow copy, only if Greenline created it. The marker goes last: if a file can't be deleted,
    /// the folder is still recognized and can be cleaned again.
    /// </summary>
    /// <param name="adoptUnmarked">The user agreed to delete this folder although its marker is gone. Default location only.</param>
    /// <exception cref="ShadowRootException">Some files are still in use.</exception>
    public static void Delete(string shadowRoot, bool adoptUnmarked = false)
    {
        var root = Path.GetFullPath(shadowRoot);
        if (!Directory.Exists(root)) return;
        if (!IsOwned(root))
        {
            // Never through a link: it could lead to a folder that has nothing to do with Greenline.
            if (!adoptUnmarked || IsLink(new DirectoryInfo(root)))
            {
                Log.Write($"Not deleting '{root}': no {MarkerFileName} marker.");
                return;
            }
            EnsureMarked(root);
        }

        for (var attempt = 1; ; attempt++)
        {
            string? blocked = null;
            foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos().ToList())
            {
                if (entry.Name != MarkerFileName) DeleteTree(entry, ref blocked);
            }
            if (blocked == null) break;

            if (attempt == DeleteAttempts)
            {
                throw new ShadowRootException(ShadowRootException.InUse,
                    $"The shadow copy could not be fully deleted: '{blocked}' is in use or protected. " +
                    "Close the programs using it (running \"dotnet build-server shutdown\" can help), then clean again.");
            }
            // Test hosts and build servers can hold files for a moment after they are stopped.
            Thread.Sleep(DeleteRetryDelay);
        }

        try
        {
            File.Delete(MarkerPath(root));
            Directory.Delete(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An empty folder is accepted by Prepare: nothing is lost.
            Log.Write($"Could not delete the empty folder '{root}': {ex.Message}");
        }
    }

    /// <summary>Deletes everything it can, read-only files included. <paramref name="blocked"/>: first path that could not be deleted.</summary>
    public static void DeleteTree(FileSystemInfo entry, ref string? blocked)
    {
        try
        {
            var isLink = IsLink(entry);
            // Copies of read-only files are read-only too, and Windows refuses to delete those.
            if (OperatingSystem.IsWindows() && !isLink && entry.Attributes.HasFlag(FileAttributes.ReadOnly))
            {
                entry.Attributes &= ~FileAttributes.ReadOnly;
            }

            // A link is removed, never followed.
            if (entry is DirectoryInfo directory && !isLink)
            {
                string? inside = null;
                foreach (var child in directory.EnumerateFileSystemInfos().ToList()) DeleteTree(child, ref inside);
                if (inside != null)
                {
                    blocked ??= inside;
                    return;
                }
            }

            entry.Delete();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // already gone
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            blocked ??= entry.FullName;
        }
    }

    private static string MarkerPath(string root) => Path.Combine(root, MarkerFileName);

    private static bool IsLink(FileSystemInfo entry) => entry.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private static bool IsSameOrInside(string path, string parent) =>
        path.Equals(parent, Paths.Comparison)
        || path.StartsWith(parent + Path.DirectorySeparatorChar, Paths.Comparison)
        || path.StartsWith(parent + Path.AltDirectorySeparatorChar, Paths.Comparison);
}

/// <summary>
/// Mirrors the user's workspace into a private folder. Builds and test runs happen there,
/// so the user's bin/obj are never locked or overwritten by instrumented assemblies.
/// </summary>
public sealed class ShadowWorkspace
{
    private readonly string _source;
    private HashSet<string>? _known;
    /// <summary>Source file → (length, write time) when it was last copied.</summary>
    private readonly Dictionary<string, (long Length, DateTime WriteTime)> _stamps = new(Paths.Comparer);

    public ShadowWorkspace(string source, string root)
    {
        _source = Path.GetFullPath(source);
        Root = Path.GetFullPath(root);
    }

    public string Root { get; }

    public void Reset()
    {
        _known = null;
        _stamps.Clear();
        if (!Directory.Exists(Root)) return;
        string? blocked = null;
        ShadowRootGuard.DeleteTree(new DirectoryInfo(Root), ref blocked);
        if (blocked != null) Log.Write($"Could not fully clean shadow copy: '{blocked}' is in use or protected.");
    }

    /// <summary>Copies new/changed files, deletes removed ones. Returns changed shadow paths.</summary>
    public List<string> Sync()
    {
        Directory.CreateDirectory(Root);
        _known ??= new HashSet<string>(FileWalker.EnumerateFiles(Root), Paths.Comparer);

        var changed = new List<string>();
        var seen = new HashSet<string>(Paths.Comparer);
        foreach (var file in FileWalker.EnumerateFiles(_source))
        {
            var relative = Path.GetRelativePath(_source, file);
            var destination = Path.Combine(Root, relative);
            seen.Add(destination);
            try
            {
                var source = new FileInfo(file);
                var target = new FileInfo(destination);
                var stamp = (source.Length, source.LastWriteTimeUtc);
                if (_stamps.TryGetValue(file, out var known))
                {
                    if (known == stamp && target.Exists) continue;
                }
                else if (target.Exists && target.Length == source.Length && SameContent(file, destination))
                {
                    // First sync since the engine started: the copy from a previous session is still valid.
                    _stamps[file] = stamp;
                    continue;
                }

                Directory.CreateDirectory(target.DirectoryName!);
                if (target.Exists && target.IsReadOnly) target.IsReadOnly = false;
                File.Copy(file, destination, overwrite: true);
                // Stamp the copy with the current time, NOT the source's: MSBuild only recompiles when an input
                // is newer than its outputs, and an edited file can keep an old timestamp (restored, unzipped...).
                File.SetLastWriteTimeUtc(destination, DateTime.UtcNow);
                _stamps[file] = stamp;
                changed.Add(destination);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Probably being written by the editor right now: it will be picked up next time.
                Log.Write($"Could not copy {relative}: {ex.Message}");
                seen.Remove(destination);
            }
        }

        foreach (var old in _known)
        {
            if (seen.Contains(old)) continue;
            try
            {
                if (File.Exists(old)) File.Delete(old);
                changed.Add(old);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Write($"Could not delete {old}: {ex.Message}");
            }
        }

        _known = seen;
        foreach (var source in _stamps.Keys.Where(k => !File.Exists(k)).ToList()) _stamps.Remove(source);
        return changed;
    }

    private static bool SameContent(string a, string b)
    {
        try
        {
            return File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

public sealed class ProjectInfo
{
    public required string Name { get; init; }
    public required string Path { get; init; }
    public required string AssemblyName { get; init; }
    public required bool IsTest { get; init; }
    public string? TargetPath { get; set; }

    /// <summary>MSBuild TargetFrameworkIdentifier: ".NETCoreApp", ".NETFramework"…</summary>
    public string? FrameworkIdentifier { get; set; }
}

public sealed class ProjectCatalog
{
    private static readonly HashSet<string> TestPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.NET.Test.Sdk", "xunit", "xunit.v3", "xunit.core", "NUnit", "MSTest", "MSTest.TestFramework",
        "TUnit", "Microsoft.Testing.Platform",
    };

    public required string Root { get; init; }
    public string? SolutionPath { get; private init; }
    public List<ProjectInfo> Projects { get; private init; } = new();
    public IEnumerable<ProjectInfo> TestProjects => Projects.Where(p => p.IsTest);
    public HashSet<string> AssemblyNames { get; private init; } = new(StringComparer.OrdinalIgnoreCase);

    public static ProjectCatalog Load(string root, string? solutionSetting)
    {
        string? solution = null;
        if (!string.IsNullOrWhiteSpace(solutionSetting))
        {
            var candidate = Path.IsPathRooted(solutionSetting) ? solutionSetting : Path.Combine(root, solutionSetting);
            if (File.Exists(candidate)) solution = Path.GetFullPath(candidate);
            else Log.Write($"Configured solution '{solutionSetting}' not found in shadow copy; falling back to auto-detection.");
        }

        solution ??= Directory.EnumerateFiles(root, "*.sln")
            .Concat(Directory.EnumerateFiles(root, "*.slnx"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        var projects = new List<ProjectInfo>();
        foreach (var file in FileWalker.EnumerateFiles(root, "*.*proj"))
        {
            var ext = System.IO.Path.GetExtension(file);
            if (!ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".fsproj", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".vbproj", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            projects.Add(Read(file));
        }

        return new ProjectCatalog
        {
            Root = root,
            SolutionPath = solution,
            Projects = projects,
            AssemblyNames = new HashSet<string>(projects.Select(p => p.AssemblyName), StringComparer.OrdinalIgnoreCase),
        };
    }

    private static ProjectInfo Read(string file)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(file);
        var assemblyName = name;
        var isTest = false;
        try
        {
            var doc = XDocument.Load(file);
            var root = doc.Root!;
            var sdk = (string?)root.Attribute("Sdk") ?? string.Empty;
            if (sdk.Contains("MSTest.Sdk", StringComparison.OrdinalIgnoreCase)) isTest = true;

            foreach (var element in root.Descendants())
            {
                switch (element.Name.LocalName)
                {
                    case "AssemblyName" when !string.IsNullOrWhiteSpace(element.Value) && !element.Value.Contains("$("):
                        assemblyName = element.Value.Trim();
                        break;
                    case "IsTestProject" when element.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase):
                        isTest = true;
                        break;
                    case "PackageReference":
                        var include = (string?)element.Attribute("Include") ?? (string?)element.Attribute("Update");
                        if (include != null && TestPackages.Contains(include)) isTest = true;
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Could not parse {file}: {ex.Message}");
        }

        // Central package management / Directory.Build.props can hide the test SDK reference.
        if (!isTest && Regex.IsMatch(name, @"(\.|^)(Unit|Integration)?Tests?$", RegexOptions.IgnoreCase))
        {
            isTest = true;
        }

        return new ProjectInfo { Name = name, Path = file, AssemblyName = assemblyName, IsTest = isTest };
    }

    /// <summary>Asks MSBuild where each test project's output assembly goes, and for which framework.</summary>
    public async Task ResolveTargetPathsAsync(EngineOptions options, CancellationToken ct)
    {
        await Task.WhenAll(TestProjects.Select(async project =>
        {
            var (targetPath, frameworkIdentifier) = await QueryTargetAsync(options, project, ct);
            project.TargetPath = targetPath ?? FindBuiltAssembly(project);
            project.FrameworkIdentifier = frameworkIdentifier;
            if (project.TargetPath is null) Log.Write($"Could not locate output assembly of {project.Name}");
            else Log.Write($"{project.Name} -> {project.TargetPath} ({frameworkIdentifier ?? "unknown framework"})");
        }));
    }

    private static async Task<(string? TargetPath, string? FrameworkIdentifier)> QueryTargetAsync(EngineOptions options, ProjectInfo project, CancellationToken ct)
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(project.Path)!;
            var result = await ProcessRunner.RunAsync(options.DotnetPath,
                new[] { "msbuild", project.Path, "-nologo", "-getProperty:TargetPath", "-getProperty:TargetFrameworks", "-getProperty:TargetFrameworkIdentifier" },
                dir, null, ct);
            if (result.ExitCode != 0) return (null, null);

            var properties = ParseProperties(result.Output);
            var targetPath = properties.GetValueOrDefault("TargetPath");
            var identifier = properties.GetValueOrDefault("TargetFrameworkIdentifier");
            var frameworks = properties.GetValueOrDefault("TargetFrameworks");
            if (string.IsNullOrWhiteSpace(targetPath) && !string.IsNullOrWhiteSpace(frameworks))
            {
                // Multi-targeting: use the first modern .NET target (net4x can't run with Greenline).
                var all = frameworks.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var chosen = all.FirstOrDefault(f => !Regex.IsMatch(f, @"^net[1-4]\d")) ?? all[0];
                result = await ProcessRunner.RunAsync(options.DotnetPath,
                    new[] { "msbuild", project.Path, "-nologo", "-getProperty:TargetPath", "-getProperty:TargetFrameworkIdentifier", $"-p:TargetFramework={chosen}" },
                    dir, null, ct);
                if (result.ExitCode != 0) return (null, null);
                properties = ParseProperties(result.Output);
                targetPath = properties.GetValueOrDefault("TargetPath");
                identifier = properties.GetValueOrDefault("TargetFrameworkIdentifier");
                Log.Write($"{project.Name} targets {frameworks}: using {chosen}");
            }

            var path = !string.IsNullOrWhiteSpace(targetPath) && File.Exists(targetPath) ? System.IO.Path.GetFullPath(targetPath) : null;
            return (path, string.IsNullOrWhiteSpace(identifier) ? null : identifier);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Write($"msbuild -getProperty failed for {project.Name}: {ex.Message}");
            return (null, null);
        }
    }

    private static Dictionary<string, string?> ParseProperties(string output)
    {
        var start = output.IndexOf('{');
        var end = output.LastIndexOf('}');
        var properties = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (start < 0 || end <= start) return properties;
        using var doc = JsonDocument.Parse(output[start..(end + 1)]);
        if (!doc.RootElement.TryGetProperty("Properties", out var props)) return properties;
        foreach (var property in props.EnumerateObject()) properties[property.Name] = property.Value.GetString();
        return properties;
    }

    private static string? FindBuiltAssembly(ProjectInfo project)
    {
        var bin = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(project.Path)!, "bin");
        if (!Directory.Exists(bin)) return null;
        return Directory.EnumerateFiles(bin, project.AssemblyName + ".dll", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{System.IO.Path.DirectorySeparatorChar}ref{System.IO.Path.DirectorySeparatorChar}"))
            .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
            .FirstOrDefault();
    }
}

public sealed record BuildError(string File, int Line, int Column, string Code, string Message);

public sealed record BuildResult(bool Success, IReadOnlyList<BuildError> Errors, string OutputTail);

public static class Builder
{
    private static readonly Regex ErrorPattern = new(
        @"^\s*(?<file>[^\r\n]+?)\((?<line>\d+),(?<col>\d+)(?:,\d+,\d+)?\)\s*:\s*error\s+(?<code>[A-Za-z]+\d+)\s*:\s*(?<msg>.+?)(?:\s+\[[^\]]+\])?\s*$",
        RegexOptions.Multiline | RegexOptions.Compiled);

    /// <summary>Errors that a NuGet restore can fix: SDK, NuGet and MSBuild errors, not compiler errors.</summary>
    private static readonly Regex RestoreErrorPattern = new(@"\berror\s+(NETSDK|NU|MSB)\d+", RegexOptions.Compiled);

    /// <summary>
    /// Errors seen when processes of a cancelled build are still finishing: output file in use, or not readable yet.
    /// </summary>
    private static readonly Regex CancelledBuildErrorPattern = new(@"\berror\s+(CS2012|CS0009|MSB3021|MSB3026|MSB3027|MSB3491)\b", RegexOptions.Compiled);

    private static readonly TimeSpan CancelledBuildDelay = TimeSpan.FromSeconds(2);

    /// <summary>A file a killed process was writing has a date just before the kill.</summary>
    private static readonly TimeSpan UnfinishedOutputAge = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A compiler killed while writing can leave a truncated assembly that looks up to date to MSBuild.
    /// Deletes the intermediate assemblies written around the cancellation, so that they are compiled again.
    /// </summary>
    public static void DeleteUnfinishedOutputs(ProjectCatalog catalog, DateTime cancelledAt)
    {
        var directories = catalog.Projects
            .Select(p => Path.Combine(Path.GetDirectoryName(p.Path)!, "obj"))
            .Append(Path.Combine(catalog.Root, "artifacts", "obj"))
            .Distinct(Paths.Comparer)
            .Where(Directory.Exists);
        foreach (var file in directories.SelectMany(d => Directory.EnumerateFiles(d, "*.dll", SearchOption.AllDirectories)).ToList())
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) >= cancelledAt - UnfinishedOutputAge) File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Write($"Could not delete {file}: {ex.Message}");
            }
        }
    }

    /// <param name="restore">
    /// False skips the NuGet restore, a large part of a small build. If the build then fails in a way a restore
    /// can fix (e.g. the NuGet cache was cleared), it is done again with the restore.
    /// </param>
    /// <param name="afterCancel">The previous build may have been killed: try again if its processes are in the way.</param>
    public static async Task<BuildResult> BuildAsync(EngineOptions options, ProjectCatalog catalog, bool restore, bool afterCancel, CancellationToken ct)
    {
        var targets = catalog.SolutionPath != null
            ? new List<string> { catalog.SolutionPath }
            : catalog.TestProjects.Select(p => p.Path).ToList();

        var errors = new List<BuildError>();
        var tail = new System.Text.StringBuilder();
        var success = true;
        foreach (var target in targets)
        {
            var result = await RunBuildAsync(options, target, restore, ct);
            if (result.ExitCode != 0 && afterCancel && CancelledBuildErrorPattern.IsMatch(result.Output))
            {
                Log.Write("Files of the cancelled build are still in use: building again.");
                await Task.Delay(CancelledBuildDelay, ct);
                result = await RunBuildAsync(options, target, restore, ct);
            }
            if (result.ExitCode != 0 && !restore && RestoreErrorPattern.IsMatch(result.Output))
            {
                Log.Write("The build without NuGet restore failed: building again with the restore.");
                result = await RunBuildAsync(options, target, restore: true, ct);
            }
            if (result.ExitCode == 0) continue;

            success = false;
            errors.AddRange(ErrorPattern.Matches(result.Output).Select(m => new BuildError(
                m.Groups["file"].Value.Trim(),
                int.Parse(m.Groups["line"].Value),
                int.Parse(m.Groups["col"].Value),
                m.Groups["code"].Value,
                m.Groups["msg"].Value.Trim())));
            tail.AppendLine(ProcessRunner.Tail(result.Output, 80));
        }

        return new BuildResult(success, errors.Distinct().ToList(), tail.ToString());
    }

    private static Task<ProcessResult> RunBuildAsync(EngineOptions options, string target, bool restore, CancellationToken ct)
    {
        var arguments = new List<string> { "build", target, "--nologo", "-v:q", "-clp:NoSummary", "-p:GenerateFullPaths=true" };
        if (!restore) arguments.Add("--no-restore");
        return ProcessRunner.RunAsync(options.DotnetPath, arguments, Path.GetDirectoryName(target)!, null, ct);
    }
}
