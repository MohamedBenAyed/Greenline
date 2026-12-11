using Xunit.Abstractions;

namespace Greenline.E2E;

/// <summary>Project setups found in real solutions.</summary>
public class RealWorldTests(ITestOutputHelper output)
{
    private async Task<(FixtureWorkspace Workspace, EngineState State)> FirstRunAsync(string fixture, EngineSession[] keep)
    {
        var workspace = FixtureWorkspace.Create(fixture);
        var engine = EngineSession.Start(workspace, output);
        keep[0] = engine;
        return (workspace, await engine.WaitForRunAsync(EngineSession.FirstRunTimeout));
    }

    private async Task AssertSingleTestCoversLine(string fixture, string testId, string file, string marker, string? expectedLog = null)
    {
        var holder = new EngineSession[1];
        var (workspace, state) = await FirstRunAsync(fixture, holder);
        using (workspace)
        using (holder[0])
        {
            Assert.Equal("passed", state.OutcomeOf(testId));
            Expect.Exactly(state.TestsCovering(file, workspace.LineOf(file, marker)), testId);
            if (expectedLog != null) Assert.Contains(expectedLog, holder[0].Log);
        }
    }

    [Fact]
    public Task Multi_target_projects_run_their_first_modern_target() =>
        AssertSingleTestCoversLine("MultiTargetSample", "TextKit.Tests.SlugTests.Lowercases_and_joins_words", "src/TextKit/Slug.cs", "slug",
            expectedLog: "targets net8.0;net9.0: using net8.0");

    [Fact]
    public Task Central_package_management_DirectoryBuildProps_and_slnx() =>
        AssertSingleTestCoversLine("CentralPackagesSample", "Billing.Tests.InvoiceTests.Adds_tax", "src/Billing/Invoice.cs", "total");

    [Fact]
    public Task Artifacts_output_layout() =>
        AssertSingleTestCoversLine("ArtifactsSample", "Units.Tests.TemperatureTests.Boiling_point", "src/Units/Temperature.cs", "to-fahrenheit");

    [Fact]
    public Task AspNet_integration_tests_with_WebApplicationFactory() =>
        AssertSingleTestCoversLine("WebAppSample", "Greetings.Api.Tests.HelloEndpointTests.Says_hello", "src/Greetings.Api/Greeter.cs", "greet");

    [Fact]
    public Task Xunit_v3() =>
        AssertSingleTestCoversLine("XunitV3Sample", "Clock.Tests.DurationTests.Formats_minutes_and_seconds", "src/Clock/Duration.cs", "format",
            expectedLog: "(VSTest)");

    [Fact]
    public async Task Microsoft_Testing_Platform_projects()
    {
        const string hot = "Weather.Tests.ForecastTests.Hot_from_25_degrees";
        const string mild = "Weather.Tests.ForecastTests.Mild_below_25_degrees";
        const string forecast = "src/Weather/Forecast.cs";
        var holder = new EngineSession[1];
        var (workspace, state) = await FirstRunAsync("TestingPlatformSample", holder);
        using (workspace)
        using (holder[0])
        {
            Assert.Equal("passed", state.OutcomeOf(hot));
            Assert.Equal("passed", state.OutcomeOf(mild));
            Expect.Exactly(state.TestsCovering(forecast, workspace.LineOf(forecast, "hot")), hot);
            Expect.Exactly(state.TestsCovering(forecast, workspace.LineOf(forecast, "mild")), mild);
            // Really ran through Microsoft.Testing.Platform, not VSTest.
            Assert.Contains("test(s) of Weather.Tests (TestingPlatform)", holder[0].Log);
        }
    }
}

/// <summary>Setups Greenline can't handle must produce a clear message, not just a log line.</summary>
public class ProblemTests(ITestOutputHelper output)
{
    [Fact]
    public async Task No_test_project_is_explained()
    {
        using var workspace = FixtureWorkspace.Create("NoTestsSample");
        using var engine = EngineSession.Start(workspace, output);

        var problem = await engine.WaitForProblemAsync("noTestProject", EngineSession.FirstRunTimeout);
        Assert.Contains("No test project found", problem.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Net_Framework_test_projects_are_explained()
    {
        using var workspace = FixtureWorkspace.Create("NetFrameworkSample");
        using var engine = EngineSession.Start(workspace, output);

        var problem = await engine.WaitForProblemAsync("unsupportedProject", EngineSession.FirstRunTimeout);
        Assert.Equal("Legacy.Tests", problem.GetProperty("project").GetString());
        Assert.Contains(".NET Framework", problem.GetProperty("message").GetString());
    }
}
