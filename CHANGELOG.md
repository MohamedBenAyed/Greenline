# Changelog

## v0.1.1 — 2026-12-23

- Status bar verdict ([#16](https://github.com/MohamedBenAyed/Greenline/issues/16)): green when every test passes (colour `greenline.statusBarPassing`), red when a test fails, orange when the build fails or the tests can't run (orange wins over red). The verdict no longer resets during a new run, and red shows as soon as the first failing test project finishes.
- [SUPPORT.md](https://github.com/MohamedBenAyed/Greenline/blob/main/SUPPORT.md): where to ask questions and how to report a bug ([#4](https://github.com/MohamedBenAyed/Greenline/issues/4)).
- Fixed: Greenline could refuse its own shadow copy folder after a partial delete, and cleaning it did nothing ([#25](https://github.com/MohamedBenAyed/Greenline/issues/25)). Cleaning now also deletes read-only files, tells you when a file is still in use, and can repair the folder.
- Fixed: in large test projects, a small edit reran all the tests ([#27](https://github.com/MohamedBenAyed/Greenline/issues/27)). The output now shows how many tests run out of the total.
- Fixed: NUnit cases named with `TestName` or `SetName` are linked to their method, so markers and hovers are right, and the status bar counts test cases like `dotnet test` ([#29](https://github.com/MohamedBenAyed/Greenline/issues/29)).

## v0.1.0 — 2026-12-12

First release.

- Builds and runs your tests on every save, in a private copy of the workspace: your `bin/obj` folders are never touched.
- Gutter markers: green (covered by passing tests), red (covered by a failing test), grey (not covered).
- Per-test coverage: hover a line to see which tests run it, then open or run them (`Ctrl+Alt+T`).
- After the first run, only the tests impacted by a change run (plus failing and new tests). Test projects run in parallel.
- Test frameworks: xUnit v2 and v3, NUnit, MSTest, on VSTest or Microsoft.Testing.Platform.
- Works with multi-target projects, central package management, `Directory.Build.props`, `.sln`/`.slnx`, the `artifacts/` output layout and ASP.NET integration tests (`WebApplicationFactory`).
- Test Explorer integration. Setting `greenline.testExplorer`: in `auto` mode, tests are not added when C# Dev Kit is installed, to avoid duplicates.
- Build errors in the Problems view; **Greenline: Show failing tests** command; failure messages in the line hover.
- Clear messages when something is missing: .NET SDK (checked at startup), test project, test runner, TRX extension.
- Security: runs only in trusted workspaces; path settings can't be set by a repository; only writes to or deletes a folder it created; **Greenline: Clean shadow copy and restart** command.
- Checked by end-to-end tests on Windows, Linux and macOS.
