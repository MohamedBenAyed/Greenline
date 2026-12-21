import * as assert from 'assert';
import * as vscode from 'vscode';
import type { GreenlineTestApi } from '../src/testApi';
import { activateGreenline, openFixtureFile, setSetting, waitForResults, waitUntil } from './helpers';

const ADD = 'Shop.Tests.CalculatorTests.Add_returns_the_sum';

describe('greenline.testExplorer, with C# Dev Kit installed', () => {
  let api: GreenlineTestApi;

  before('run the fixture tests', async () => {
    assert.ok(vscode.extensions.getExtension('ms-dotnettools.csdevkit'), 'The fake C# Dev Kit is not loaded');
    api = await activateGreenline();
    await waitForResults(api, await openFixtureFile('src/Shop/Calculator.cs'));
  });

  after(() => setSetting('testExplorer', undefined));

  it('auto (default): the tests are not added, Dev Kit already lists them', () => {
    assert.strictEqual(api.testExplorerTests(), undefined);
  });

  it('on: the tests are added anyway', async () => {
    await setSetting('testExplorer', 'on');
    await waitUntil(
      () => api.testExplorerTests()?.includes(ADD) === true,
      () => `Listed: ${api.testExplorerTests()}`,
    );
  });
});
