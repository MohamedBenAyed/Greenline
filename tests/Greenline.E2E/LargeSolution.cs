using System.Text;

namespace Greenline.E2E;

/// <summary>
/// Generates a solution with many projects: class libraries that depend on each other, and one test
/// project (xUnit, NUnit or MSTest in turn) for every three libraries. Every test passes.
/// </summary>
public sealed class LargeSolution
{
    private const int LibrariesPerTestProject = 3;
    private const int ClassesPerLibrary = 10;

    private readonly FixtureWorkspace _workspace;

    private LargeSolution(FixtureWorkspace workspace, int projects)
    {
        _workspace = workspace;
        TestProjects = Math.Max(1, projects / (LibrariesPerTestProject + 1));
        Libraries = Math.Max(1, projects - TestProjects);
    }

    public int Libraries { get; }
    public int TestProjects { get; }
    public int Projects => Libraries + TestProjects;

    /// <summary>Full names of all generated tests.</summary>
    public HashSet<string> TestIds { get; } = new();

    /// <summary>A file that only <see cref="IsolatedTests"/> execute, in the middle of the dependency chain.</summary>
    public string IsolatedFile => $"src/{Library(Libraries / 2)}/Service1.cs";

    public string[] IsolatedTests => TestsOf(Libraries / 2, 1);

    public static LargeSolution Generate(FixtureWorkspace workspace, int projects)
    {
        var solution = new LargeSolution(workspace, projects);
        for (var i = 0; i < solution.Libraries; i++) solution.WriteLibrary(i);
        for (var i = 0; i < solution.TestProjects; i++) solution.WriteTestProject(i);
        solution.WriteSolutionFile();
        return solution;
    }

    private static string Library(int index) => $"Lib{index:000}";

    private string TestProject(int index) => $"Suite{index:000}.Tests";

    /// <summary>The last test project takes the libraries left over by the division.</summary>
    private int TestProjectOf(int library) => Math.Min(library / LibrariesPerTestProject, TestProjects - 1);

    private string[] TestsOf(int library, int service)
    {
        var type = $"{TestProject(TestProjectOf(library))}.{Library(library)}Service{service}Tests";
        return new[] { $"{type}.Adds", $"{type}.Classifies" };
    }

    private void WriteLibrary(int index)
    {
        // The previous library, and one further away: builds have a real dependency graph to follow.
        var references = new[] { index - 1, index - 7 }.Where(i => i >= 0).ToList();
        Write($"src/{Library(index)}/{Library(index)}.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">

              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
                <Nullable>enable</Nullable>
              </PropertyGroup>

              <ItemGroup>
            {string.Join('\n', references.Select(i => $"    <ProjectReference Include=\"../{Library(i)}/{Library(i)}.csproj\" />"))}
              </ItemGroup>

            </Project>
            """);

        for (var service = 0; service < ClassesPerLibrary; service++)
        {
            // Service0 calls the previous library, so its tests cover several projects.
            var start = service == 0 && index > 0 ? $"{Library(index - 1)}.Service0.Add(value) - {index - 1}" : "value";
            Write($"src/{Library(index)}/Service{service}.cs", $$"""
                namespace {{Library(index)}};

                public static class Service{{service}}
                {
                    public static int Add(int value)
                    {
                        var result = {{start}} + {{index}}; // @add
                        return result;
                    }

                    public static string Classify(int value)
                    {
                        if (value < 0)
                        {
                            return "negative";
                        }

                        return value == 0 ? "zero" : "positive";
                    }
                }
                """);
        }
    }

    private void WriteTestProject(int index)
    {
        var (packages, ns, classAttribute, testAttribute, equal) = (index % 3) switch
        {
            0 => (new[] { ("xunit", "2.9.2"), ("xunit.runner.visualstudio", "2.8.2") }, "Xunit", "", "[Fact]", "Assert.Equal"),
            1 => (new[] { ("NUnit", "4.2.2"), ("NUnit3TestAdapter", "4.6.0") }, "NUnit.Framework", "[TestFixture]", "[Test]", "Check.Equal"),
            _ => (new[] { ("MSTest.TestFramework", "3.6.1"), ("MSTest.TestAdapter", "3.6.1") }, "Microsoft.VisualStudio.TestTools.UnitTesting", "[TestClass]", "[TestMethod]", "Assert.AreEqual"),
        };
        var name = TestProject(index);
        var libraries = Enumerable.Range(0, Libraries).Where(l => TestProjectOf(l) == index).ToList();

        Write($"tests/{name}/{name}.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">

              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
                <RollForward>Major</RollForward>
                <Nullable>enable</Nullable>
                <IsPackable>false</IsPackable>
                <IsTestProject>true</IsTestProject>
              </PropertyGroup>

              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.11.1" />
            {string.Join('\n', packages.Select(p => $"    <PackageReference Include=\"{p.Item1}\" Version=\"{p.Item2}\" />"))}
              </ItemGroup>

              <ItemGroup>
            {string.Join('\n', libraries.Select(l => $"    <ProjectReference Include=\"../../src/{Library(l)}/{Library(l)}.csproj\" />"))}
              </ItemGroup>

            </Project>
            """);

        if (equal == "Check.Equal")
        {
            Write($"tests/{name}/Check.cs", $$"""
                using NUnit.Framework;

                namespace {{name}};

                internal static class Check
                {
                    public static void Equal<T>(T expected, T actual) => Assert.That(actual, Is.EqualTo(expected));
                }
                """);
        }

        foreach (var library in libraries)
        {
            for (var service = 0; service < ClassesPerLibrary; service++)
            {
                TestIds.UnionWith(TestsOf(library, service));
                var target = $"global::{Library(library)}.Service{service}";
                Write($"tests/{name}/{Library(library)}Service{service}Tests.cs", $$"""
                    using {{ns}};

                    namespace {{name}};

                    {{classAttribute}}
                    public class {{Library(library)}}Service{{service}}Tests
                    {
                        {{testAttribute}}
                        public void Adds() => {{equal}}({{ExpectedSum(library)}}, {{target}}.Add(1));

                        {{testAttribute}}
                        public void Classifies()
                        {
                            {{equal}}("negative", {{target}}.Classify(-1));
                            {{equal}}("zero", {{target}}.Classify(0));
                            {{equal}}("positive", {{target}}.Classify(1));
                        }
                    }
                    """);
            }
        }
    }

    /// <summary>Add(1): every Service0 removes what the previous library added, so the chain never grows.</summary>
    private static int ExpectedSum(int library) => 1 + library;

    private void WriteSolutionFile()
    {
        var projects = Enumerable.Range(0, Libraries).Select(i => $"src/{Library(i)}/{Library(i)}.csproj")
            .Concat(Enumerable.Range(0, TestProjects).Select(i => $"tests/{TestProject(i)}/{TestProject(i)}.csproj"))
            .Select((path, i) => (Path: path, Id: $"{{{i + 1:X8}-0000-0000-0000-000000000000}}"))
            .ToList();

        var sln = new StringBuilder();
        sln.AppendLine();
        sln.AppendLine("Microsoft Visual Studio Solution File, Format Version 12.00");
        sln.AppendLine("# Visual Studio Version 17");
        foreach (var (path, id) in projects)
        {
            sln.AppendLine($"Project(\"{{9A19103F-16F7-4668-BE54-9A1E7A4F7556}}\") = \"{Path.GetFileNameWithoutExtension(path)}\", \"{path.Replace('/', '\\')}\", \"{id}\"");
            sln.AppendLine("EndProject");
        }
        sln.AppendLine("Global");
        sln.AppendLine("\tGlobalSection(SolutionConfigurationPlatforms) = preSolution");
        sln.AppendLine("\t\tDebug|Any CPU = Debug|Any CPU");
        sln.AppendLine("\tEndGlobalSection");
        sln.AppendLine("\tGlobalSection(ProjectConfigurationPlatforms) = postSolution");
        foreach (var (_, id) in projects)
        {
            sln.AppendLine($"\t\t{id}.Debug|Any CPU.ActiveCfg = Debug|Any CPU");
            sln.AppendLine($"\t\t{id}.Debug|Any CPU.Build.0 = Debug|Any CPU");
        }
        sln.AppendLine("\tEndGlobalSection");
        sln.AppendLine("EndGlobal");
        Write("Large.sln", sln.ToString());
    }

    private void Write(string relativePath, string content)
    {
        var path = _workspace.File(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
