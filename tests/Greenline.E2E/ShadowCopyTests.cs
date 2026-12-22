using System.Text.Json;
using Xunit.Abstractions;

namespace Greenline.E2E;

/// <summary>Open files can only block a delete on Windows.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows only.";
    }
}

/// <summary>Cleaning, losing and repairing the shadow copy folder (#25).</summary>
public sealed class ShadowCopyTests(ITestOutputHelper output) : IDisposable
{
    private const string Marker = ".greenline-shadow";
    private const string Calculator = "src/Shop/Calculator.cs";

    private readonly string _temp = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "greenline-e2e", "Shadow-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
    }

    [Fact]
    public async Task Clean_deletes_read_only_files_and_runs_again()
    {
        using var workspace = FixtureWorkspace.Create("XunitSample");
        using var engine = EngineSession.Start(workspace, output);
        await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);
        var leftover = Path.Combine(engine.ShadowRoot, "src", "read-only.txt");
        File.WriteAllText(leftover, "x");
        File.SetAttributes(leftover, FileAttributes.ReadOnly);

        engine.Send(new { type = "clean" });
        await WaitForCleanRunAsync(engine);

        Assert.False(File.Exists(leftover));
        Assert.True(File.Exists(Path.Combine(engine.ShadowRoot, Marker)));
    }

    [WindowsFact]
    public async Task Clean_with_a_file_in_use_says_so_and_works_once_it_is_released()
    {
        using var workspace = FixtureWorkspace.Create("XunitSample");
        using var engine = EngineSession.Start(workspace, output);
        await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);

        using (new FileStream(Path.Combine(engine.ShadowRoot, "src", "in-use.txt"), FileMode.Create, FileAccess.Write, FileShare.None))
        {
            engine.Send(new { type = "clean" });
            var error = await WaitForErrorAsync(engine, "shadowInUse");
            Assert.Contains("in-use.txt", error);
            Assert.True(File.Exists(Path.Combine(engine.ShadowRoot, Marker)), "The marker must stay while files remain");
        }

        engine.Send(new { type = "clean" });
        await WaitForCleanRunAsync(engine);
    }

    [Fact]
    public async Task Deleting_the_folder_while_the_engine_runs_is_repaired_by_the_next_run()
    {
        using var workspace = FixtureWorkspace.Create("XunitSample");
        using var engine = EngineSession.Start(workspace, output);
        await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);
        // What a user does by hand. Build servers can still hold a file: the marker is what matters here.
        File.Delete(Path.Combine(engine.ShadowRoot, Marker));
        try { Directory.Delete(engine.ShadowRoot, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { output.WriteLine(ex.Message); }

        workspace.Edit(Calculator, code => code + "\n// edited\n");
        engine.Send(new { type = "changed" });
        await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);

        Assert.True(File.Exists(Path.Combine(engine.ShadowRoot, Marker)));
    }

    [Fact]
    public async Task Default_folder_without_marker_is_deleted_only_when_the_user_agrees()
    {
        using var workspace = FixtureWorkspace.Create("XunitSample");
        string root;
        using (var first = EngineSession.Start(workspace, output, shadowRoot: null, tempDirectory: NewFolder("first")))
        {
            await first.WaitForAsync("the first build", m => HasState(m, "building"), EngineSession.RunTimeout);
            root = Assert.Single(Directory.GetDirectories(Path.Combine(first.ShadowRoot, "greenline")));
        }

        // Same workspace, same folder name, in a temp directory where only a leftover file exists.
        var temp = NewFolder("second");
        root = Path.Combine(temp, "greenline", Path.GetFileName(root));
        Directory.CreateDirectory(root);
        var leftover = Path.Combine(root, "leftover.txt");
        File.WriteAllText(leftover, "x");

        using var engine = EngineSession.Start(workspace, output, shadowRoot: null, tempDirectory: temp);
        await WaitForErrorAsync(engine, "shadowUnmarked");

        engine.Send(new { type = "clean" });
        await WaitForErrorAsync(engine, "shadowUnmarked");
        Assert.True(File.Exists(leftover));

        engine.Send(new { type = "clean", force = true });
        await WaitForCleanRunAsync(engine);
        Assert.False(File.Exists(leftover));
        Assert.True(File.Exists(Path.Combine(root, Marker)));
    }

    [Fact]
    public async Task Folder_chosen_by_the_user_is_never_deleted()
    {
        using var workspace = FixtureWorkspace.Create("XunitSample");
        var chosen = NewFolder("documents");
        var file = Path.Combine(chosen, "important.txt");
        File.WriteAllText(file, "keep me");

        // The session deletes its own shadow folder at the end: assert before that.
        using var engine = EngineSession.Start(workspace, output, shadowRoot: chosen, tempDirectory: null);
        await WaitForErrorAsync(engine, "shadowNotOwned");

        engine.Send(new { type = "clean", force = true });
        await WaitForErrorAsync(engine, "shadowNotOwned");
        Assert.Equal("keep me", File.ReadAllText(file));
        Assert.False(File.Exists(Path.Combine(chosen, Marker)));
    }

    private string NewFolder(string name) => Directory.CreateDirectory(Path.Combine(_temp, name)).FullName;

    private static async Task WaitForCleanRunAsync(EngineSession engine)
    {
        var state = await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);
        Assert.Equal("passed", state.OutcomeOf("Shop.Tests.CalculatorTests.Add_returns_the_sum"));
    }

    private static async Task<string> WaitForErrorAsync(EngineSession engine, string code)
    {
        var message = await engine.WaitForAsync($"error '{code}'", m => HasState(m, "error"), EngineSession.RunTimeout);
        Assert.Equal(code, message.TryGetProperty("code", out var actual) ? actual.GetString() : null);
        return message.GetProperty("message").GetString()!;
    }

    private static bool HasState(JsonElement message, string state) =>
        EngineSession.Type(message) == "status" && message.GetProperty("state").GetString() == state;
}
