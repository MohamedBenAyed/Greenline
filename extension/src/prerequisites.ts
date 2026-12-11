import { execFile } from 'child_process';
import * as vscode from 'vscode';

export const DOTNET_DOWNLOAD_URL = 'https://dotnet.microsoft.com/download';
const MINIMUM_SDK_MAJOR = 8;

export type SdkCheck =
  | { ok: true; versions: string[] }
  | { ok: false; reason: 'notFound' | 'tooOld' | 'error'; detail: string };

/** Runs `dotnet --list-sdks` and checks that a .NET 8+ SDK is installed. */
export function checkDotnetSdk(dotnet: string, cwd: string | undefined): Promise<SdkCheck> {
  return new Promise((resolve) => {
    execFile(dotnet, ['--list-sdks'], { cwd, timeout: 20_000, windowsHide: true }, (error, stdout) => {
      if (error) {
        const code = (error as NodeJS.ErrnoException).code;
        resolve({
          ok: false,
          reason: code === 'ENOENT' ? 'notFound' : 'error',
          detail: code === 'ENOENT' ? `"${dotnet}" was not found` : error.message,
        });
        return;
      }
      const versions = stdout
        .split(/\r?\n/)
        .map((line) => line.trim().split(' ')[0])
        .filter((v) => /^\d+\.\d+/.test(v));
      const usable = versions.filter((v) => Number(v.split('.')[0]) >= MINIMUM_SDK_MAJOR);
      resolve(usable.length ? { ok: true, versions } : { ok: false, reason: 'tooOld', detail: versions.join(', ') || 'none' });
    });
  });
}

/** Explains a failed SDK check with actions that fix it. */
export async function showSdkProblem(check: Exclude<SdkCheck, { ok: true }>): Promise<void> {
  const message =
    check.reason === 'notFound'
      ? 'Greenline needs the .NET SDK (8 or newer), but the "dotnet" command was not found. Install the .NET SDK, or set "greenline.dotnetPath".'
      : check.reason === 'tooOld'
        ? `Greenline needs the .NET 8 SDK or newer. Installed SDKs: ${check.detail}.`
        : `Greenline could not run "dotnet --list-sdks": ${check.detail}`;
  const choice = await vscode.window.showErrorMessage(message, 'Download .NET', 'Set dotnet path', 'Retry');
  if (choice === 'Download .NET') {
    await vscode.env.openExternal(vscode.Uri.parse(DOTNET_DOWNLOAD_URL));
  } else if (choice === 'Set dotnet path') {
    await vscode.commands.executeCommand('workbench.action.openSettings', 'greenline.dotnetPath');
  } else if (choice === 'Retry') {
    await vscode.commands.executeCommand('greenline.start');
  }
}
