# Changelog

## Unreleased

- New setting `greenline.testExplorer` (`auto` / `on` / `off`). In `auto` mode, tests are not added to Test Explorer when C# Dev Kit is installed, to avoid duplicates.
- New command **Greenline: Show failing tests**; failure messages in the line hover and in the output.
- End-to-end tests run in CI on Windows, Linux and macOS: xUnit v2/v3, NUnit, MSTest, multi-target projects, central package management with `Directory.Build.props` and `.slnx`, `artifacts/` layout, ASP.NET with `WebApplicationFactory`, Microsoft.Testing.Platform.
- **Microsoft.Testing.Platform support**: test projects that are their own executable (MSTest.Sdk, MSTest/NUnit runners, xUnit v3) run as `dotnet MyTests.dll`. The .NET 10 `global.json` test runner setting no longer breaks VSTest projects.
- Multi-target test projects run their first modern .NET target.
- Clear messages: missing .NET SDK (checked at startup), no test project found, .NET Framework test projects, missing test runner or TRX extension, engine stopped unexpectedly.
- Fixed: an edited file with an old timestamp was not recompiled.
- Fixed: generated code from NuGet packages (e.g. Microsoft.NET.Test.Sdk's `Main`) appeared in coverage.

## v0.1.0 — 2026-12-10

First release.

- Build and run tests on save, in a shadow copy.
- Gutter coverage markers and per-test coverage (hover, `Ctrl+Alt+T`).
- Impacted-tests-only runs; test projects run in parallel.
- Test Explorer integration, build errors in the Problems view, status bar menu.
- Security: Workspace Trust, machine-scoped path settings, guarded shadow copy folder, hover links limited to Greenline commands, **Greenline: Clean shadow copy and restart** command.
