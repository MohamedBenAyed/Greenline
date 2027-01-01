using System.Text.Json;
using Xunit.Abstractions;

namespace Greenline.E2E;

/// <summary>A save while a cycle is running cancels it, and the new cycle covers both saves (#5).</summary>
public class CancellationTests(ITestOutputHelper output)
{
    private const string Formatter = "src/Shop/Formatter.cs";
    private const string Calculator = "src/Shop/Calculator.cs";
    private const string Price = "Shop.Tests.FormatterTests.Price_has_two_decimals";
    private const string Add = "Shop.Tests.CalculatorTests.Add_returns_the_sum";

    [Fact]
    public async Task Saving_during_the_tests_stops_them_and_reports_only_the_second_state()
    {
        using var workspace = FixtureWorkspace.Create("XunitSample");
        using var engine = EngineSession.Start(workspace, output);
        await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);

        // Much longer than the timeout of a run: the test only passes if the processes are really stopped.
        const string wait = "System.Threading.Thread.Sleep(600_000); return amount";
        workspace.Edit(Formatter, code => code.Replace("return amount", wait));
        engine.Send(new { type = "changed" });
        await WaitForStatusAsync(engine, "running");
        await Task.Delay(TimeSpan.FromSeconds(3)); // the test host is started

        workspace.Edit(Formatter, code => code.Replace(wait, "return amount"));
        engine.Send(new { type = "changed" });
        await WaitForCancellationAsync(engine);

        var state = await engine.WaitForRunAsync(EngineSession.RunTimeout);
        Assert.Contains(Price, state.RanIds);
        Assert.Equal("passed", state.OutcomeOf(Price));
    }

    [Fact]
    public async Task Saving_during_the_build_keeps_the_changes_of_both_saves()
    {
        using var workspace = FixtureWorkspace.Create("XunitSample");
        using var engine = EngineSession.Start(workspace, output);
        await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);

        workspace.Edit(Formatter, code => code.Replace("\" EUR\"", "\" euros\""));
        engine.Send(new { type = "changed" });
        await WaitForStatusAsync(engine, "building");

        workspace.Edit(Calculator, code => code.Replace("return a + b; // @add", "return a - b; // @add"));
        engine.Send(new { type = "changed" });
        await WaitForCancellationAsync(engine);

        var state = await engine.WaitForRunAsync(EngineSession.RunTimeout);
        Assert.Contains(Price, state.RanIds);
        Assert.Contains(Add, state.RanIds);
        Assert.Equal("failed", state.OutcomeOf(Price));
        Assert.Equal("failed", state.OutcomeOf(Add));
    }

    [Fact]
    public async Task Saving_during_the_first_run_still_runs_every_test()
    {
        using var workspace = FixtureWorkspace.Create("XunitSample");
        using var engine = EngineSession.Start(workspace, output);
        await WaitForStatusAsync(engine, "building");

        workspace.Edit(Formatter, code => code.Replace("\" EUR\"", "\" euros\""));
        engine.Send(new { type = "changed" });
        await WaitForCancellationAsync(engine);

        var state = await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);
        Assert.Equal(6, state.RanIds.Count);
        Assert.Equal("failed", state.OutcomeOf(Price));
    }

    private static Task<JsonElement> WaitForStatusAsync(EngineSession engine, string status) =>
        engine.WaitForAsync($"status '{status}'",
            m => EngineSession.Type(m) == "status" && m.GetProperty("state").GetString() == status, EngineSession.RunTimeout);

    /// <summary>No result of the cancelled cycle may come before the cancellation.</summary>
    private static Task<JsonElement> WaitForCancellationAsync(EngineSession engine) =>
        engine.WaitForAsync("cycleCancelled", m =>
        {
            Assert.False(EngineSession.Type(m) == "state" && m.GetProperty("ranIds").GetArrayLength() > 0, "The cancelled cycle reported results.");
            return EngineSession.Type(m) == "cycleCancelled";
        }, TimeSpan.FromSeconds(30));
}
