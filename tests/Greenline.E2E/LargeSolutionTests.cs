using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Xunit.Abstractions;

namespace Greenline.E2E;

/// <summary>Skipped unless GREENLINE_LARGE_SOLUTION gives the number of projects: it takes several minutes.</summary>
public sealed class LargeSolutionFactAttribute : FactAttribute
{
    public LargeSolutionFactAttribute()
    {
        if (Projects == null) Skip = "Set GREENLINE_LARGE_SOLUTION to a number of projects to run it.";
    }

    public static int? Projects =>
        int.TryParse(Environment.GetEnvironmentVariable("GREENLINE_LARGE_SOLUTION"), out var projects) && projects > 1 ? projects : null;
}

/// <summary>
/// Greenline on a generated solution with many projects: no error, the right tests run, and how long it takes.
/// Durations are reported, never asserted: CI machines are too irregular for that.
/// </summary>
public class LargeSolutionTests(ITestOutputHelper output)
{
    private const int Edits = 3;
    private static readonly TimeSpan FirstRunTimeout = TimeSpan.FromMinutes(25);
    private static readonly TimeSpan EditTimeout = TimeSpan.FromMinutes(10);

    [LargeSolutionFact]
    public async Task Works_on_a_large_solution_and_reports_durations()
    {
        using var workspace = FixtureWorkspace.CreateEmpty("Large");
        var solution = LargeSolution.Generate(workspace, LargeSolutionFactAttribute.Projects!.Value);

        var clock = Stopwatch.StartNew();
        using var engine = EngineSession.Start(workspace, output);
        var first = await MeasureRunAsync(engine, clock, FirstRunTimeout);

        Expect.Exactly(first.State.RanIds, solution.TestIds.ToArray());
        Assert.All(first.State.Outcomes, test => Assert.True(test.Value == "passed", $"{test.Key}: {test.Value}"));
        Expect.Exactly(first.State.TestsCovering(solution.IsolatedFile, workspace.LineOf(solution.IsolatedFile, "add")), solution.IsolatedTests[0]);

        var edits = new List<Run>();
        for (var i = 1; i <= Edits; i++)
        {
            workspace.Edit(solution.IsolatedFile, code => code.Replace("; // @add", $" + {i} - {i}; // @add"));
            clock.Restart();
            engine.Send(new { type = "changed" });
            var run = await MeasureRunAsync(engine, clock, EditTimeout);

            Expect.Exactly(run.State.RanIds, solution.IsolatedTests);
            Assert.All(solution.IsolatedTests, id => Assert.Equal("passed", run.State.OutcomeOf(id)));
            edits.Add(run);
        }

        Report(solution, first, edits, engine.PeakMemoryMb);
    }

    private sealed record Run(EngineState State, TimeSpan Total, Dictionary<string, TimeSpan> Phases);

    /// <summary>Waits for the end of a run, timing each phase the engine announces. Any reported error fails the test.</summary>
    private static async Task<Run> MeasureRunAsync(EngineSession engine, Stopwatch clock, TimeSpan timeout)
    {
        var phases = new Dictionary<string, TimeSpan>();
        var phase = "waiting";
        var phaseStart = TimeSpan.Zero;

        void EndPhase(string next)
        {
            var now = clock.Elapsed;
            phases[phase] = phases.GetValueOrDefault(phase) + (now - phaseStart);
            (phase, phaseStart) = (next, now);
        }

        var message = await engine.WaitForAsync("a completed test run", m =>
        {
            switch (EngineSession.Type(m))
            {
                case "status":
                    var state = m.GetProperty("state").GetString()!;
                    if (state == "error") throw Failure(engine, m);
                    // "idle" closes the previous run: it can arrive after its results.
                    if (state != "idle") EndPhase(state);
                    return false;
                case "buildFailed" or "problem" or "testsFailed":
                    throw Failure(engine, m);
                case "state":
                    return m.GetProperty("ranIds").GetArrayLength() > 0;
                default:
                    return false;
            }
        }, timeout);

        EndPhase("done");
        return new Run(new EngineState(message), clock.Elapsed, phases);
    }

    private static Exception Failure(EngineSession engine, JsonElement message)
    {
        var log = engine.Log;
        return new Xunit.Sdk.XunitException($"The engine reported an error: {message}\n---- engine log ----\n{log[Math.Max(0, log.Length - 10_000)..]}");
    }

    private void Report(LargeSolution solution, Run first, List<Run> edits, long peakMemoryMb)
    {
        var edit = edits.OrderBy(r => r.Total).ElementAt(edits.Count / 2);
        var phases = new[] { "waiting", "syncing", "building", "instrumenting", "running" };

        var report = new StringBuilder();
        report.AppendLine($"### Large solution: {solution.Projects} projects, {solution.TestIds.Count} tests");
        report.AppendLine();
        report.AppendLine($"{RuntimeInformation.OSDescription}, {Environment.ProcessorCount} cores. {solution.TestProjects} test projects, 2 at a time. Engine memory peak: {peakMemoryMb} MB.");
        report.AppendLine();
        report.AppendLine($"| | First full run | Small edit (median of {edits.Count}) |");
        report.AppendLine("| --- | ---: | ---: |");
        report.AppendLine($"| **Total** | **{Seconds(first.Total)}** | **{Seconds(edit.Total)}** |");
        foreach (var phase in phases)
        {
            report.AppendLine($"| {phase} | {Seconds(first.Phases.GetValueOrDefault(phase))} | {Seconds(edit.Phases.GetValueOrDefault(phase))} |");
        }
        report.AppendLine();
        report.AppendLine($"All small edits: {string.Join(", ", edits.Select(r => Seconds(r.Total)))}. The first run includes the NuGet restore.");

        output.WriteLine(report.ToString());
        var path = Environment.GetEnvironmentVariable("GREENLINE_PERF_REPORT");
        if (!string.IsNullOrEmpty(path)) File.WriteAllText(path, report.ToString());
    }

    private static string Seconds(TimeSpan time) => time.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";
}
