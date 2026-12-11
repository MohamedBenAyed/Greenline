# Greenline

**Continuous unit testing for .NET in VS Code.**

Greenline brings the NCrunch / Live Unit Testing experience to VS Code: on every save it builds, runs the impacted tests, and shows line by line which tests cover your code and whether they pass.

- **Gutter markers**: green (covered, passing), red (covered by a failing test), grey (not covered).
- **Per-test coverage**: hover a line to see which tests run it, then open or run them (`Ctrl+Alt+T`).
- **Impacted tests only**: after the first full run, only the tests affected by your change run.
- **Non-intrusive**: everything happens in a shadow copy, so your `bin/obj` folders are never touched.

Supports xUnit, NUnit and MSTest (VSTest) on .NET 8+.

## Install

1. Download `greenline-<version>.vsix` from the [releases](https://github.com/MohamedBenAyed/Greenline/releases).
2. Run `code --install-extension greenline-<version>.vsix` (or Extensions view → `…` → **Install from VSIX…**).
3. Open a .NET folder and trust it (Workspace Trust).

Requires the .NET 8+ SDK.

## Build from source

```bash
./build.sh      # macOS / Linux
.\build.ps1     # Windows
```

Requires the .NET 8+ SDK and Node.js 18+. To debug the extension, open `extension/` in VS Code and press **F5**.

End-to-end tests run the engine on the xUnit, NUnit and MSTest solutions in `tests/fixtures`:

```bash
dotnet test tests/Greenline.E2E   # after build.sh / build.ps1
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
- No .NET Framework, and no pure Microsoft.Testing.Platform mode (e.g. TUnit).
- No debugging: use C# Dev Kit for that.

## License

[MIT](LICENSE)
