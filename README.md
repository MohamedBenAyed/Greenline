# Greenline

**Continuous unit testing for .NET in VS Code.**

Greenline runs your .NET tests continuously in VS Code: on every save it builds, runs the impacted tests, and shows line by line which tests cover your code and whether they pass.

- **Gutter markers**: green (covered, passing), red (covered by a failing test), grey (not covered).
- **Per-test coverage**: hover a line to see which tests run it, then open or run them (`Ctrl+Alt+T`).
- **Status bar verdict**: green when every test passes, red as soon as one test fails, orange when the build fails or the tests can't run. The last verdict stays visible while the next run is in progress. To change the green, set `greenline.statusBarPassing` in `workbench.colorCustomizations`.
- **Impacted tests only**: after the first full run, only the tests affected by your change run.
- **Non-intrusive**: everything happens in a shadow copy, so your `bin/obj` folders are never touched.

Supports xUnit (v2 and v3), NUnit and MSTest, on VSTest or Microsoft.Testing.Platform, for projects targeting .NET (Core) 3.1+. Works with multi-target projects, central package management, `.sln`/`.slnx`, the `artifacts/` output layout and ASP.NET integration tests (`WebApplicationFactory`). Each of these is checked in CI on Windows, Linux and macOS.

## Install

1. In VS Code, open the Extensions view, search for **Greenline** (publisher `mohamedbenayed`) and install it. Or run:

   ```bash
   code --install-extension mohamedbenayed.greenline --pre-release
   ```

2. Open a .NET folder and trust it (Workspace Trust).

Greenline is on the [Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=mohamedbenayed.greenline). Versions before 1.0.0 are published as pre-releases.

Requires the .NET 8+ SDK. Greenline checks for it at startup and tells you what to install if it's missing.

To install without the Marketplace, download `greenline-<version>.vsix` from the [releases](https://github.com/MohamedBenAyed/Greenline/releases) and run `code --install-extension greenline-<version>.vsix` (or Extensions view → `…` → **Install from VSIX…**).

## Build from source

```bash
./build.sh      # macOS / Linux
.\build.ps1     # Windows
```

Requires the .NET 8+ SDK and Node.js 22+. To debug the extension, open `extension/` in VS Code and press **F5**.

End-to-end tests run the engine on the xUnit, NUnit and MSTest solutions in `tests/fixtures`:

```bash
dotnet test tests/Greenline.E2E   # after build.sh / build.ps1
```

Extension tests run the extension in a real VS Code (downloaded on first use), on the same fixtures:

```bash
cd extension && npm test          # after build.sh / build.ps1
```

The large solution check generates a solution with many projects in a temporary folder, runs the engine on it and reports the durations. CI runs it on every pull request to `main`. To run it yourself, set the number of projects:

```bash
GREENLINE_LARGE_SOLUTION=60 dotnet test tests/Greenline.E2E --filter LargeSolutionTests --logger "console;verbosity=detailed"
```

## Settings

- `greenline.testExplorer`: `auto` (default) adds Greenline's tests to VS Code's Test Explorer, unless C# Dev Kit is installed: Dev Kit already lists the same tests, so they would appear twice. Results always show in the gutter, the hover and the status bar. **Greenline: Show failing tests** lists failures.
- `greenline.runImpactedOnly`, `greenline.autoRun`, `greenline.solution`: see the Settings UI.

## How it works

A C# engine (`Greenline.Engine`) syncs the workspace into a shadow copy, builds it, and instruments the assemblies with Mono.Cecil. It then runs `dotnet test` with a startup hook (`Greenline.Runtime`) that records which test executes which line. The TypeScript extension shows the results. The extension and engine talk over stdin/stdout: no network, no telemetry.

## Security

Greenline builds and runs the code of the opened folder, so only use it on code you trust. It only runs in trusted workspaces, and path settings can't be set by a repository. It only writes to or deletes a shadow folder it created itself.

## Limitations

- Runs on save only (not on unsaved edits).
- No .NET Framework test projects (Greenline says so when it finds one).
- Microsoft.Testing.Platform projects need the `Microsoft.Testing.Extensions.TrxReport` package (included by MSTest.Sdk). Without the VSTest bridge (MSTest, NUnit), Greenline reruns the whole project instead of only the impacted tests. TUnit is not tested yet.
- No debugging: use C# Dev Kit for that.
- Builds that need the `.git` folder (GitVersion, Nerdbank.GitVersioning) fail: the shadow copy doesn't include it.
- Multi-root workspaces: only the first folder is used.
- Tests inherited from an abstract class aren't linked to their source.

## Support

Questions, bug reports, and how to copy the Greenline output or clean the shadow copy: see [SUPPORT.md](SUPPORT.md).

## License

[MIT](LICENSE)
