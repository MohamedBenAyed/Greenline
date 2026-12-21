import { defineConfig } from '@vscode/test-cli';

// One entry per VS Code launch: the opened folder can't change during a run.
// Needs the published engine in extension/engine (build.sh / build.ps1).
export default defineConfig({
  tests: [
    {
      label: 'coverage',
      files: 'out-test/test/coverage.test.js',
      workspaceFolder: '../tests/fixtures/XunitSample',
      // The first run restores packages and builds the solution.
      mocha: { ui: 'bdd', timeout: 7 * 60_000 },
    },
  ],
});
