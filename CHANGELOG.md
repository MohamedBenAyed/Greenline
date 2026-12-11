# Changelog

## Unreleased

- New setting `greenline.testExplorer` (`auto` / `on` / `off`). In `auto` mode, tests are not added to Test Explorer when C# Dev Kit is installed, to avoid duplicates.
- New command **Greenline: Show failing tests**; failure messages in the line hover and in the output.
- End-to-end tests (xUnit, NUnit, MSTest) run in CI on Windows, Linux and macOS.

## v0.1.0 — 2026-12-10

First release.

- Build and run tests on save, in a shadow copy.
- Gutter coverage markers and per-test coverage (hover, `Ctrl+Alt+T`).
- Impacted-tests-only runs; test projects run in parallel.
- Test Explorer integration, build errors in the Problems view, status bar menu.
- Security: Workspace Trust, machine-scoped path settings, guarded shadow copy folder, hover links limited to Greenline commands, **Greenline: Clean shadow copy and restart** command.
