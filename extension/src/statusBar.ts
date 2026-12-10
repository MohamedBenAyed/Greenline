import * as vscode from 'vscode';
import { Model } from './model';
import { StatusMessage } from './protocol';

const BUSY = new Set(['starting', 'syncing', 'building', 'instrumenting', 'running']);

export class StatusBar implements vscode.Disposable {
  private readonly item = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Left, 50);
  private state: StatusMessage['state'] | 'stopped' = 'stopped';
  private message = '';

  constructor(private readonly model: Model) {
    this.item.command = 'greenline.menu';
    this.item.show();
    this.render();
    model.onDidChange(() => this.render());
  }

  setStatus(status: StatusMessage): void {
    this.state = status.state;
    this.message = status.message ?? '';
    this.render();
  }

  setStopped(reason = 'Engine stopped'): void {
    this.state = 'stopped';
    this.message = reason;
    this.render();
  }

  private render(): void {
    const { passed, failed, notRun, total } = this.model.counts();
    const counts = total === 0 ? '' : ` $(pass) ${passed}  $(error) ${failed}` + (notRun ? `  $(circle-outline) ${notRun}` : '');

    let icon = '$(beaker)';
    if (BUSY.has(this.state)) icon = '$(sync~spin)';
    else if (this.state === 'buildFailed') icon = '$(tools)';
    else if (this.state === 'error') icon = '$(warning)';
    else if (this.state === 'paused') icon = '$(debug-pause)';
    else if (this.state === 'stopped') icon = '$(circle-slash)';

    this.item.text = `${icon} Greenline${counts}`;
    this.item.tooltip = `Greenline: ${this.message || this.state}\nClick for actions`;

    if (this.state === 'buildFailed' || this.state === 'error' || failed > 0) {
      this.item.backgroundColor = new vscode.ThemeColor('statusBarItem.errorBackground');
    } else {
      this.item.backgroundColor = undefined;
    }
  }

  dispose(): void {
    this.item.dispose();
  }
}
