import * as assert from 'assert';
import type { GreenlineTestApi } from '../src/testApi';
import { activateGreenline, openFixtureFile, setSetting, waitForResults, waitUntil } from './helpers';

const ADD = 'Shop.Tests.CalculatorTests.Add_returns_the_sum';

describe('greenline.testExplorer, without C# Dev Kit', () => {
  let api: GreenlineTestApi;

  before('run the fixture tests', async () => {
    api = await activateGreenline();
    await waitForResults(api, await openFixtureFile('src/Shop/Calculator.cs'));
  });

  after(() => setSetting('testExplorer', undefined));

  it('auto (default): the tests are in Test Explorer', () => {
    assert.ok(api.testExplorerTests()?.includes(ADD), `Listed: ${api.testExplorerTests()}`);
  });

  it('off: the tests are removed', async () => {
    await setSetting('testExplorer', 'off');
    await waitUntil(
      () => api.testExplorerTests() === undefined,
      () => `Still listed: ${api.testExplorerTests()}`,
    );
  });

  it('on: the tests are back without a new run', async () => {
    await setSetting('testExplorer', 'on');
    await waitUntil(
      () => api.testExplorerTests()?.includes(ADD) === true,
      () => `Listed: ${api.testExplorerTests()}`,
    );
  });
});
