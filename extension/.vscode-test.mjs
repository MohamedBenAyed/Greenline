import { defineConfig } from '@vscode/test-cli';

// The first run restores packages and builds the solution.
const mocha = { ui: 'bdd', timeout: 7 * 60_000 };

// One entry per VS Code launch: the opened folder can't change during a run.
// Needs the published engine in extension/engine (build.sh / build.ps1).
export default defineConfig({
  tests: [
    {
      label: 'xunit',
      files: ['out-test/test/coverage.test.js', 'out-test/test/testExplorer.test.js'],
      workspaceFolder: '../tests/fixtures/XunitSample',
      mocha,
    },
    {
      label: 'dev-kit',
      files: 'out-test/test/devKit.test.js',
      workspaceFolder: '../tests/fixtures/XunitSample',
      // An empty extension with C# Dev Kit's id: Greenline only checks that it is installed.
      extensionDevelopmentPath: ['.', 'test/fake-csdevkit'],
      mocha,
    },
    {
      label: 'popups',
      files: 'out-test/test/popups.test.js',
      workspaceFolder: '../tests/fixtures/NoTestsSample',
      mocha,
    },
  ],
});
