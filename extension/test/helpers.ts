import * as assert from 'assert';
import * as vscode from 'vscode';
import type { GreenlineTestApi, Marker } from '../src/testApi';

const EXTENSION_ID = 'mohamedbenayed.greenline';
const FIRST_RUN_TIMEOUT_MS = 6 * 60_000;

export async function activateGreenline(): Promise<GreenlineTestApi> {
  const extension = vscode.extensions.getExtension<GreenlineTestApi | undefined>(EXTENSION_ID);
  assert.ok(extension, `${EXTENSION_ID} is not loaded`);
  const api = await extension.activate();
  assert.ok(api, 'activate() must return the test API when VS Code runs tests');
  return api;
}

/** Opens a file of the fixture solution in the editor. */
export async function openFixtureFile(relativePath: string): Promise<vscode.TextDocument> {
  const folder = vscode.workspace.workspaceFolders?.[0];
  assert.ok(folder, 'No folder is open');
  const document = await vscode.workspace.openTextDocument(vscode.Uri.joinPath(folder.uri, relativePath));
  await vscode.window.showTextDocument(document);
  return document;
}

/** 1-based line of the "// @marker" comment in a fixture file. */
export function lineOf(document: vscode.TextDocument, marker: string): number {
  const pattern = new RegExp(`@${marker}(?![\\w-])`);
  const index = document.getText().split(/\r?\n/).findIndex((line) => pattern.test(line));
  assert.ok(index >= 0, `Marker @${marker} not found in ${document.fileName}`);
  return index + 1;
}

/** Waits until the tests ran and the document has its final markers. */
export async function waitForResults(api: GreenlineTestApi, document: vscode.TextDocument): Promise<void> {
  await waitUntil(
    () => {
      const markers = api.markers(document.uri);
      return markers.some((m) => m.status === 'passing') && !markers.some((m) => m.status === 'pending');
    },
    () => `No test results in the editor.\nMarkers: ${JSON.stringify(api.markers(document.uri))}\n${engineLog(api)}`,
    FIRST_RUN_TIMEOUT_MS,
  );
}

export async function waitUntil(condition: () => boolean, explain: () => string, timeoutMs = 30_000): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  while (!condition()) {
    if (Date.now() > deadline) {
      assert.fail(explain());
    }
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
}

export function engineLog(api: GreenlineTestApi): string {
  return `Engine log:\n${api.engineLog() || '(engine not started)'}`;
}

/** Changes a greenline.* user setting. undefined restores the default. */
export async function setSetting(name: string, value: unknown): Promise<void> {
  await vscode.workspace.getConfiguration('greenline').update(name, value, vscode.ConfigurationTarget.Global);
}

export function markerAt(api: GreenlineTestApi, document: vscode.TextDocument, marker: string): Marker {
  const line = lineOf(document, marker);
  const found = api.markers(document.uri).filter((m) => m.line === line);
  assert.strictEqual(found.length, 1, `Expected one marker on line ${line} (@${marker}), found ${JSON.stringify(found)}`);
  return found[0];
}

/** Names of the tests listed in a hover, without Markdown escapes. */
export function testsInHover(marker: Marker): string[] {
  return [...marker.hover.matchAll(/\[((?:\\.|[^\]\\])*)\]\(command:greenline\.goToTest/g)].map((m) => m[1].replace(/\\(.)/g, '$1'));
}
