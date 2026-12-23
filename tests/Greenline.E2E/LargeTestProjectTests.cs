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

    /// <summary>Cases named with TestName or SetName are reported by NUnit under that name only (#29).</summary>
    [Fact]
    public async Task Renamed_NUnit_cases_are_results_of_their_method()
    {
        using var workspace = FixtureWorkspace.CreateEmpty("Named");
        WriteProjects(workspace, "nunit");
        Write(workspace, "src/App/Edited.cs", Source("Edited"));
        Write(workspace, "src/App/Other.cs", Source("Other"));
        var ordinary = WriteTests(workspace, "nunit", "Edited", 1).Single();
        const string renamedFile = "tests/App.Tests/RenamedTests.cs";
        Write(workspace, renamedFile, $$"""
            using System.Collections.Generic;
            using NUnit.Framework;

            namespace {{Namespace}};

            public class RenamedTests
            {
                [TestCase(1, TestName = "First case")]
                [TestCase(2, TestName = "Price v1.2 (with discount)")]
                [TestCase(3)]
                public void Named_in_attribute(int value) => Assert.That(App.Other.Next(value), Is.EqualTo(value + 1));

                private static IEnumerable<TestCaseData> Cases()
                {
                    yield return new TestCaseData(4).SetName("Same name");
                    yield return new TestCaseData(5).SetName("Same name");
                }

                [TestCaseSource(nameof(Cases))]
                public void Named_in_source(int value) => Assert.That(App.Other.Next(value), Is.EqualTo(value + 1));
            }
            """);
        var inAttribute = $"{Namespace}.RenamedTests.Named_in_attribute";
        var inSource = $"{Namespace}.RenamedTests.Named_in_source";

        using var engine = EngineSession.Start(workspace, output);
        var first = await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);
        AssertCases(first, (ordinary, 1, 0), (inAttribute, 3, 0), (inSource, 2, 0));
        Expect.Exactly(first.TestsCovering("src/App/Other.cs", workspace.LineOf("src/App/Other.cs", "next")), inAttribute, inSource);

        // Unrelated edit: not selected.
        workspace.Edit("src/App/Edited.cs", code => code.Replace("value + 1", "1 + value"));
        engine.Send(new { type = "changed" });
        var unrelated = await engine.WaitForRunAsync(EngineSession.RunTimeout);
        Expect.Exactly(unrelated.RanIds, ordinary);
        Assert.Contains("Running 1 of 3 test(s)", engine.Log);

        // Edit of the code they execute: all their cases run, and the message says which one failed.
        workspace.Edit("src/App/Other.cs", code => code.Replace("value + 1", "value + 2"));
        engine.Send(new { type = "changed" });
        var broken = await engine.WaitForRunAsync(EngineSession.RunTimeout);
        Expect.Exactly(broken.RanIds, inAttribute, inSource);
        AssertCases(broken, (ordinary, 1, 0), (inAttribute, 0, 3), (inSource, 0, 2));
        Assert.Contains("[Price v1.2 (with discount)]", MessageOf(broken, inAttribute));

        // Another name: the old one leaves nothing behind.
        workspace.Edit("src/App/Other.cs", code => code.Replace("value + 2", "value + 1"));
        workspace.Edit(renamedFile, code => code.Replace("First case", "New name"));
        engine.Send(new { type = "changed" });
        var renamed = await engine.WaitForRunAsync(EngineSession.RunTimeout);
        AssertCases(renamed, (ordinary, 1, 0), (inAttribute, 3, 0), (inSource, 2, 0));
    }

    /// <summary>These tests are known, no others, with these numbers of passed and failed cases.</summary>
    private static void AssertCases(EngineState state, params (string Id, int Passed, int Failed)[] expected)
    {
        var actual = state.Message.GetProperty("tests").EnumerateArray()
            .Select(t => (t.GetProperty("id").GetString()!, t.GetProperty("cases").GetProperty("passed").GetInt32(), t.GetProperty("cases").GetProperty("failed").GetInt32()))
            .OrderBy(t => t.Item1, StringComparer.Ordinal);
        Assert.Equal(expected.OrderBy(t => t.Id, StringComparer.Ordinal), actual);
    }

    private static string MessageOf(EngineState state, string id) =>
        state.Message.GetProperty("tests").EnumerateArray().Single(t => t.GetProperty("id").GetString() == id).GetProperty("message").GetString()!;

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
            public static int Next(int value) => value + 1; // @next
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
