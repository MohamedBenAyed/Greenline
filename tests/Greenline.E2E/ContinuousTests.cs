using Xunit.Abstractions;

namespace Greenline.E2E;

/// <summary>What happens after the first run, when the user edits and saves files.</summary>
public class ContinuousTests(ITestOutputHelper output)
{
    private const string Formatter = "src/Shop/Formatter.cs";
    private const string Calculator = "src/Shop/Calculator.cs";
    private const string Price = "Shop.Tests.FormatterTests.Price_has_two_decimals";
    private const string SquareFails = "Shop.Tests.CalculatorTests.Square_fails_on_purpose";

    [Fact]
    public async Task Editing_a_file_reruns_only_impacted_and_failing_tests()
    {
        using var workspace = FixtureWorkspace.Create("XunitSample");
        using var engine = EngineSession.Start(workspace, output);
        await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);

        // Break the price format: only the Formatter test covers this file.
        workspace.Edit(Formatter, code => code.Replace("\" EUR\"", "\" euros\""));
        engine.Send(new { type = "changed" });

        var started = await engine.WaitForAsync("runStarted", m => EngineSession.Type(m) == "runStarted", EngineSession.RunTimeout);
        var ids = started.GetProperty("ids").EnumerateArray().Select(e => e.GetString()!).ToList();
        // The impacted test, plus the test that was already failing. Nothing else.
        Expect.Exactly(ids, Price, SquareFails);

        var state = await engine.WaitForRunAsync(EngineSession.RunTimeout);
        Assert.Equal("failed", state.OutcomeOf(Price));
        Assert.Equal("passed", state.OutcomeOf("Shop.Tests.CalculatorTests.Add_returns_the_sum")); // kept from the first run
    }

    [Fact]
    public async Task Failing_tests_are_reported_before_the_run_ends()
    {
        using var workspace = FixtureWorkspace.Create("XunitSample");
        using var engine = EngineSession.Start(workspace, output);

        // Messages are read in order: testsFailed must come before the "state" that ends the run.
        var failed = await engine.WaitForAsync("testsFailed", m => EngineSession.Type(m) == "testsFailed", EngineSession.FirstRunTimeout);
        Assert.Equal("Shop.Tests", failed.GetProperty("project").GetString());
        Assert.Contains(SquareFails, failed.GetProperty("ids").EnumerateArray().Select(e => e.GetString()));
        Assert.False(failed.TryGetProperty("error", out _));

        var state = await engine.WaitForRunAsync(EngineSession.RunTimeout);
        Assert.Equal("failed", state.OutcomeOf(SquareFails));
    }

    [Fact]
    public async Task Build_errors_point_to_the_workspace_file_and_recover_after_a_fix()
    {
        using var workspace = FixtureWorkspace.Create("XunitSample");
        using var engine = EngineSession.Start(workspace, output);
        await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);

        workspace.Edit(Calculator, code => code.Replace("return a + b; // @add", "return a + ; // @add"));
        engine.Send(new { type = "changed" });

        var failed = await engine.WaitForAsync("buildFailed", m => EngineSession.Type(m) == "buildFailed", EngineSession.RunTimeout);
        var error = failed.GetProperty("errors").EnumerateArray().First();
        Assert.Equal(Path.GetFileName(Calculator), Path.GetFileName(error.GetProperty("file").GetString()));
        Assert.StartsWith(workspace.Path, error.GetProperty("file").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(workspace.LineOf(Calculator, "add"), error.GetProperty("line").GetInt32());

        workspace.Edit(Calculator, code => code.Replace("return a + ; // @add", "return a + b; // @add"));
        engine.Send(new { type = "changed" });

        var state = await engine.WaitForRunAsync(EngineSession.RunTimeout);
        Assert.Equal("passed", state.OutcomeOf("Shop.Tests.CalculatorTests.Add_returns_the_sum"));
    }

    [Fact]
    public async Task Run_all_and_run_selected_tests_on_request()
    {
        using var workspace = FixtureWorkspace.Create("XunitSample");
        using var engine = EngineSession.Start(workspace, output);
        await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);

        engine.Send(new { type = "runTests", ids = new[] { Price } });
        var state = await engine.WaitForRunAsync(EngineSession.RunTimeout);
        Expect.Exactly(state.RanIds, Price);

        engine.Send(new { type = "runAll" });
        state = await engine.WaitForRunAsync(EngineSession.RunTimeout);
        Assert.Equal(6, state.RanIds.Count);
    }
}
