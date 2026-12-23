import * as assert from 'assert';
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import * as vscode from 'vscode';
import type { GreenlineTestApi } from '../src/testApi';
import { activateGreenline, engineLog, setSetting, waitUntil } from './helpers';

interface Popup {
  kind: 'information' | 'warning' | 'error';
  message: string;
  actions: unknown[];
}

describe('Problem popups', () => {
  const popups: Popup[] = [];
  const original = {
    showInformationMessage: vscode.window.showInformationMessage,
    showWarningMessage: vscode.window.showWarningMessage,
    showErrorMessage: vscode.window.showErrorMessage,
  };
  let api: GreenlineTestApi;

  before('record the popups instead of showing them', async () => {
    const record = (kind: Popup['kind']) => async (message: string, ...actions: unknown[]) => {
      popups.push({ kind, message, actions });
      return undefined; // dismissed
    };
    Object.assign(vscode.window, {
      showInformationMessage: record('information'),
      showWarningMessage: record('warning'),
      showErrorMessage: record('error'),
    });
    api = await activateGreenline();
  });

  after(async () => {
    Object.assign(vscode.window, original);
    await setSetting('dotnetPath', undefined);
    await setSetting('shadowRoot', undefined);
  });

  /** Restarts the engine (its popup may have been shown before this suite started) and waits for a popup. */
  async function popupAfterRestart(text: RegExp): Promise<Popup> {
    popups.length = 0;
    await vscode.commands.executeCommand('greenline.restart');
    await waitUntil(
      () => popups.some((p) => text.test(p.message)),
      () => `No popup matches ${text}.\nPopups: ${JSON.stringify(popups)}\n${engineLog(api)}`,
      2 * 60_000,
    );
    return popups.find((p) => text.test(p.message))!;
  }

  it('says that the folder has no test project', async () => {
    const popup = await popupAfterRestart(/No test project found/);
    assert.strictEqual(popup.kind, 'information');
    assert.deepStrictEqual(popup.actions, ['Open settings', 'Show output']);
  });

  it('refuses a chosen shadow copy folder with other files, without offering to delete it', async () => {
    const folder = fs.mkdtempSync(path.join(os.tmpdir(), 'greenline-not-ours-'));
    try {
      fs.writeFileSync(path.join(folder, 'important.txt'), 'keep me');
      await setSetting('shadowRoot', folder);
      const popup = await popupAfterRestart(/was not created by Greenline/);
      assert.strictEqual(popup.kind, 'error');
      assert.deepStrictEqual(popup.actions, ['Show output']);
      assert.deepStrictEqual(fs.readdirSync(folder), ['important.txt']);
    } finally {
      await setSetting('shadowRoot', undefined);
      fs.rmSync(folder, { recursive: true, force: true });
    }
  });

  it('says that the .NET SDK is missing', async () => {
    await setSetting('dotnetPath', 'greenline-no-such-dotnet');
    const popup = await popupAfterRestart(/"dotnet" command was not found/);
    assert.strictEqual(popup.kind, 'error');
    assert.deepStrictEqual(popup.actions, ['Download .NET', 'Set dotnet path', 'Retry']);
  });
});
