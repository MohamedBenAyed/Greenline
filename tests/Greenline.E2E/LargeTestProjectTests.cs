using System.Text;
using Xunit.Abstractions;

namespace Greenline.E2E;

/// <summary>In a test project with many tests, a small edit runs the impacted tests and no others (#27).</summary>
public class LargeTestProjectTests(ITestOutputHelper output)
{
    private const string Namespace = "Contoso.Ordering.Application.Tests.Integration";
    private const int TestsPerClass = 20;

    private static readonly Dictionary<string, (string Packages, string Using, string Class, string Test, string Check)> Frameworks = new()
    {
        ["xunit"] = ("""<PackageReference Include="xunit" Version="2.9.2" /><PackageReference Include="xunit.runner.visualstudio" Version="2.8.2" />""",
            "Xunit", "", "[Fact]", "Assert.Equal(expected, actual)"),
        ["nunit"] = ("""<PackageReference Include="NUnit" Version="4.2.2" /><PackageReference Include="NUnit3TestAdapter" Version="4.6.0" />""",
            "NUnit.Framework", "[TestFixture]", "[Test]", "Assert.That(actual, Is.EqualTo(expected))"),
        ["mstest"] = ("""<PackageReference Include="MSTest.TestFramework" Version="3.6.1" /><PackageReference Include="MSTest.TestAdapter" Version="3.6.1" />""",
            "Microsoft.VisualStudio.TestTools.UnitTesting", "[TestClass]", "[TestMethod]", "Assert.AreEqual(expected, actual)"),
    };

    [Theory]
    [InlineData("xunit", 300)]
    [InlineData("nunit", 300)]
    [InlineData("mstest", 300)]
    [InlineData("xunit", 1200)] // more than one condition per test allows: selected by class
    public async Task Edit_runs_only_the_impacted_tests(string framework, int impacted)
    {
        using var workspace = FixtureWorkspace.CreateEmpty("Many");
        WriteProjects(workspace, framework);
        Write(workspace, "src/App/Edited.cs", Source("Edited"));
        Write(workspace, "src/App/Other.cs", Source("Other"));
        var expected = WriteTests(workspace, framework, "Edited", impacted);
        var others = WriteTests(workspace, framework, "Other", 400);

        using var engine = EngineSession.Start(workspace, output);
        var first = await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);
        Expect.Exactly(first.RanIds, expected.Concat(others).ToArray());

        workspace.Edit("src/App/Edited.cs", code => code.Replace("value + 1", "1 + value"));
        engine.Send(new { type = "changed" });
        var second = await engine.WaitForRunAsync(EngineSession.RunTimeout);

        Expect.Exactly(second.RanIds, expected.ToArray());
        Assert.All(expected, id => Assert.Equal("passed", second.OutcomeOf(id)));
        Assert.Contains($"Running {impacted} of {impacted + 400} test(s)", engine.Log);
    }

    [Fact]
    public async Task Tests_without_a_result_under_their_name_run_only_when_their_code_changes()
    {
        using var workspace = FixtureWorkspace.CreateEmpty("Named");
        WriteProjects(workspace, "nunit");
        Write(workspace, "src/App/Edited.cs", Source("Edited"));
        Write(workspace, "src/App/Other.cs", Source("Other"));
        var ordinary = WriteTests(workspace, "nunit", "Edited", 1);
        Write(workspace, "tests/App.Tests/RenamedTests.cs", $$"""
            using NUnit.Framework;

            namespace {{Namespace}};

            public class RenamedTests
            {
                [TestCase(1, TestName = "Custom_name")]
                public void Original_name(int value) => Assert.That(App.Other.Next(value), Is.EqualTo(2));
            }
            """);

        using var engine = EngineSession.Start(workspace, output);
        var first = await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);
        Assert.Contains(first.RanIds, id => id.EndsWith("Custom_name", StringComparison.Ordinal));
        Assert.Null(first.OutcomeOf($"{Namespace}.RenamedTests.Original_name"));

        // Unrelated edit: before the fix, Original_name was selected on every save.
        workspace.Edit("src/App/Edited.cs", code => code.Replace("value + 1", "1 + value"));
        engine.Send(new { type = "changed" });
        var second = await engine.WaitForRunAsync(EngineSession.RunTimeout);
        Expect.Exactly(second.RanIds, ordinary.ToArray());
        Assert.Contains("Running 1 of 3 test(s)", engine.Log);

        // Edit of the code it executes: it must run, although its result has another name.
        workspace.Edit("src/App/Other.cs", code => code.Replace("value + 1", "value + 2"));
        engine.Send(new { type = "changed" });
        var third = await engine.WaitForRunAsync(EngineSession.RunTimeout);
        var renamed = Assert.Single(third.RanIds);
        Assert.EndsWith("Custom_name", renamed);
        Assert.Equal("failed", third.OutcomeOf(renamed));
    }

    private static void Write(FixtureWorkspace workspace, string relativePath, string content)
    {
        var path = workspace.File(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string Source(string name) => $$"""
        namespace App;

        public static class {{name}}
        {
            public static int Next(int value) => value + 1;
        }
        """;

    private static void WriteProjects(FixtureWorkspace workspace, string framework)
    {
        Write(workspace, "src/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        Write(workspace, "tests/App.Tests/App.Tests.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
                <RollForward>Major</RollForward>
                <IsPackable>false</IsPackable>
                <IsTestProject>true</IsTestProject>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.11.1" />
                {Frameworks[framework].Packages}
                <ProjectReference Include="../../src/App/App.csproj" />
              </ItemGroup>
            </Project>
            """);
    }

    /// <summary>Writes test classes that only execute the given source class. Returns the ids of their tests.</summary>
    private static List<string> WriteTests(FixtureWorkspace workspace, string framework, string target, int count)
    {
        var (_, import, classAttribute, testAttribute, check) = Frameworks[framework];
        var ids = new List<string>();
        for (var start = 0; start < count; start += TestsPerClass)
        {
            var type = $"{target}Service_with_a_long_class_name_{start / TestsPerClass:000}_Tests";
            var methods = new StringBuilder();
            for (var i = start; i < Math.Min(start + TestsPerClass, count); i++)
            {
                var method = $"Next_returns_the_following_number_for_value_{i:0000}";
                ids.Add($"{Namespace}.{type}.{method}");
                methods.AppendLine($"    {testAttribute} public void {method}() => Check({i + 1}, App.{target}.Next({i}));");
            }
            Write(workspace, $"tests/App.Tests/{type}.cs", $$"""
                using {{import}};

                namespace {{Namespace}};

                {{classAttribute}}
                public class {{type}}
                {
                    private static void Check(int expected, int actual) => {{check}};

                {{methods}}
                }
                """);
        }
        return ids;
    }
}
