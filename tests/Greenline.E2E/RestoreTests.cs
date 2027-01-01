using Xunit.Abstractions;

namespace Greenline.E2E;

/// <summary>The NuGet restore is skipped when it can't change anything, and only then (#30).</summary>
public class RestoreTests(ITestOutputHelper output)
{
    private const string Formatter = "src/Shop/Formatter.cs";
    private const string Project = "src/Shop/Shop.csproj";
    private const string Price = "Shop.Tests.FormatterTests.Price_has_two_decimals";
    private const string WithRestore = "Building with NuGet restore";
    private const string WithoutRestore = "Building without NuGet restore";
    private const string RestoredAfterFailure = "building again with the restore";

    [Fact]
    public async Task Editing_code_builds_without_restore()
    {
        using var workspace = FixtureWorkspace.Create("XunitSample");
        using var engine = EngineSession.Start(workspace, output);
        await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);
        Assert.Contains(WithRestore, engine.Log);
        Assert.DoesNotContain(WithoutRestore, engine.Log);

        workspace.Edit(Formatter, code => code.Replace("\" EUR\"", "\" euros\""));
        engine.Send(new { type = "changed" });

        var state = await engine.WaitForRunAsync(EngineSession.RunTimeout);
        Assert.Equal("failed", state.OutcomeOf(Price)); // the edit was really built
        Assert.Contains(WithoutRestore, engine.Log);
        Assert.DoesNotContain(RestoredAfterFailure, engine.Log);
    }

    [Fact]
    public async Task Adding_a_package_and_a_project_reference_works_without_restarting()
    {
        using var workspace = FixtureWorkspace.Create("XunitSample");
        using var engine = EngineSession.Start(workspace, output);
        await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);

        Directory.CreateDirectory(workspace.File("src/Extra"));
        File.Copy(workspace.File(Project), workspace.File("src/Extra/Extra.csproj"));
        File.WriteAllText(workspace.File("src/Extra/Currency.cs"), "namespace Extra;\n\npublic static class Currency\n{\n    public static string Suffix => \" EUR\";\n}\n");
        workspace.Edit(Project, xml => xml.Replace("</Project>", """
              <ItemGroup>
                <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
                <ProjectReference Include="../Extra/Extra.csproj" />
              </ItemGroup>

            </Project>
            """));
        workspace.Edit(Formatter, code => code.Replace("\" EUR\"", "Newtonsoft.Json.JsonConvert.DeserializeObject<string>(Newtonsoft.Json.JsonConvert.SerializeObject(Extra.Currency.Suffix))"));
        engine.Send(new { type = "changed" });

        var state = await engine.WaitForRunAsync(EngineSession.RunTimeout);
        Assert.Equal("passed", state.OutcomeOf(Price));
        Assert.DoesNotContain(WithoutRestore, engine.Log);
    }

    [Fact]
    public async Task A_missing_restore_is_repaired()
    {
        using var workspace = FixtureWorkspace.Create("XunitSample");
        using var engine = EngineSession.Start(workspace, output);
        await engine.WaitForRunAsync(EngineSession.FirstRunTimeout);

        File.Delete(Path.Combine(engine.ShadowRoot, "src", "src", "Shop", "obj", "project.assets.json"));
        workspace.Edit(Formatter, code => code.Replace("\" EUR\"", "\" euros\""));
        engine.Send(new { type = "changed" });

        var state = await engine.WaitForRunAsync(EngineSession.RunTimeout);
        Assert.Equal("failed", state.OutcomeOf(Price));
        Assert.Contains(RestoredAfterFailure, engine.Log);
    }
}
