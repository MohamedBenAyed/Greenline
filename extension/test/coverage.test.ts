import * as assert from 'assert';
import * as vscode from 'vscode';
import type { GreenlineTestApi } from '../src/testApi';
import { activateGreenline, markerAt, openFixtureFile, testsInHover, waitForResults } from './helpers';

describe('Greenline on the xUnit fixture', () => {
  let api: GreenlineTestApi;

  before('the extension activates', async () => {
    api = await activateGreenline();
  });

  it('registers its commands', async () => {
    const commands = await vscode.commands.getCommands(true);
    for (const command of ['greenline.start', 'greenline.runAll', 'greenline.showCoveringTests']) {
      assert.ok(commands.includes(command), `${command} is not registered`);
    }
  });

  describe('in the editor, after the first run', () => {
    let calculator: vscode.TextDocument;

    before('run the fixture tests', async () => {
      calculator = await openFixtureFile('src/Shop/Calculator.cs');
      await waitForResults(api, calculator);
    });

    it('marks a line covered by a passing test as passing', () => {
      assert.strictEqual(markerAt(api, calculator, 'add').status, 'passing');
    });

    it('marks a line covered by a failing test as failing', () => {
      assert.strictEqual(markerAt(api, calculator, 'square').status, 'failing');
    });

    it('marks a line that no test executes as uncovered', () => {
      assert.strictEqual(markerAt(api, calculator, 'never-called').status, 'uncovered');
    });

    it('lists the tests covering the line in the hover, and only those', () => {
      assert.deepStrictEqual(testsInHover(markerAt(api, calculator, 'add')), ['CalculatorTests.Add_returns_the_sum']);
    });

    it('shows the failure message in the hover', () => {
      const marker = markerAt(api, calculator, 'square');
      assert.deepStrictEqual(testsInHover(marker), ['CalculatorTests.Square_fails_on_purpose']);
      assert.match(marker.hover, /^> .*Assert/m);
    });

    it('says in the hover that no test executes an uncovered line', () => {
      assert.match(markerAt(api, calculator, 'never-called').hover, /no test executes this line/);
    });

    it('removes the markers when coverage is hidden, and brings them back', async () => {
      await vscode.commands.executeCommand('greenline.toggleCoverage');
      assert.deepStrictEqual(api.markers(calculator.uri), []);
      await vscode.commands.executeCommand('greenline.toggleCoverage');
      assert.strictEqual(markerAt(api, calculator, 'add').status, 'passing');
    });
  });
});
