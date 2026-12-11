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

/// <summary>
/// Protects the shadow copy folder: Greenline only ever writes into, or deletes, a folder it created itself
/// (marked with <see cref="MarkerFileName"/>), never a drive root and never a folder overlapping the workspace.
/// On Linux/macOS the folder is created readable by the current user only.
/// </summary>
public static class ShadowRootGuard
{
    public const string MarkerFileName = ".greenline-shadow";

    public static void Prepare(string shadowRoot, string workspaceRoot)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(shadowRoot));
        var workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));

        if (string.Equals(Path.GetPathRoot(root), root, Paths.Comparison) || IsSameOrInside(root, workspace) || IsSameOrInside(workspace, root))
        {
            throw new InvalidOperationException(
                $"Refusing to use '{root}' as shadow copy folder: it is a drive root or overlaps the workspace.");
        }

        var marker = Path.Combine(root, MarkerFileName);
        if (Directory.Exists(root))
        {
            if (!File.Exists(marker) && Directory.EnumerateFileSystemEntries(root).Any())
            {
                throw new InvalidOperationException(
                    $"Refusing to use '{root}' as shadow copy folder: it is not empty and was not created by Greenline.");
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(root);
        }
        else
        {
            Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        if (!File.Exists(marker))
        {
            File.WriteAllText(marker, "Created by the Greenline VS Code extension (shadow copy). Safe to delete.");
        }
    }

    public static bool IsOwned(string root) => File.Exists(Path.Combine(root, MarkerFileName));

    /// <summary>Deletes the whole shadow copy, only if Greenline created it.</summary>
    public static void Delete(string shadowRoot)
    {
        var root = Path.GetFullPath(shadowRoot);
        if (!Directory.Exists(root)) return;
        if (!IsOwned(root))
        {
            Log.Write($"Not deleting '{root}': no {MarkerFileName} marker.");
            return;
        }

        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Could not fully delete shadow copy: {ex.Message}");
        }
    }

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
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Could not fully clean shadow copy: {ex.Message}");
        }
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

    public static async Task<BuildResult> BuildAsync(EngineOptions options, ProjectCatalog catalog, CancellationToken ct)
    {
        var targets = catalog.SolutionPath != null
            ? new List<string> { catalog.SolutionPath }
            : catalog.TestProjects.Select(p => p.Path).ToList();

        var errors = new List<BuildError>();
        var tail = new System.Text.StringBuilder();
        var success = true;
        foreach (var target in targets)
        {
            var result = await ProcessRunner.RunAsync(options.DotnetPath,
                new[] { "build", target, "--nologo", "-v:q", "-clp:NoSummary", "-p:GenerateFullPaths=true" },
                Path.GetDirectoryName(target)!, null, ct);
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
}
