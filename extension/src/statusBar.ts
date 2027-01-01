import * as vscode from 'vscode';
import { Model, Verdict } from './model';
import { StatusMessage, TestsFailedMessage } from './protocol';

const BUSY = new Set(['starting', 'syncing', 'building', 'instrumenting', 'running']);

export class StatusBar implements vscode.Disposable {
  private readonly item = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Left, 50);
  private state: StatusMessage['state'] | 'stopped' = 'stopped';
  private message = '';
  /** Last verdict: stays visible while a new cycle runs, until a new result replaces it. */
  private verdict: Verdict = 'none';
  /** Verdict before the current cycle, to come back to if it is cancelled. */
  private verdictBefore: Verdict = 'none';
  /** The current cycle built successfully (tests are instrumented or running). */
  private buildOk = false;
  /** Orange was set during the current cycle: a failing test must not turn it red. */
  private brokenThisCycle = false;

  constructor(private readonly model: Model) {
    this.item.command = 'greenline.menu';
    this.item.show();
    this.render();
    model.onDidChange(() => this.render());
  }

  setStatus(status: StatusMessage): void {
    this.state = status.state;
    this.message = status.message ?? '';
    switch (status.state) {
      case 'syncing':
        this.verdictBefore = this.verdict;
        this.buildOk = false;
        this.brokenThisCycle = false;
        break;
      case 'instrumenting':
        this.buildOk = true;
        break;
      case 'buildFailed':
      case 'error':
        this.setBroken();
        break;
      case 'idle':
      case 'paused':
        // The cycle built but ended without running tests (e.g. no impacted test): show the known results.
        if (this.buildOk && !this.brokenThisCycle) {
          this.verdict = this.model.verdict();
        }
        this.buildOk = false;
        break;
    }
    this.render();
  }

  /** A test project finished with failures: show it now, without waiting for the other projects. */
  testsFailed(message: TestsFailedMessage): void {
    if (!this.buildOk) {
      return;
    }
    if (message.error) {
      this.setBroken();
    } else if (!this.brokenThisCycle) {
      this.verdict = 'failing';
    }
    this.render();
  }

  /** The cycle was stopped by a new save: forget what it already reported. */
  cycleCancelled(): void {
    this.verdict = this.verdictBefore;
    this.buildOk = false;
    this.brokenThisCycle = false;
    this.render();
  }

  /** A test run ended and the model holds its results. */
  runFinished(): void {
    if (!this.brokenThisCycle) {
      this.verdict = this.model.verdict();
    }
    this.render();
  }

  setStopped(reason = 'Engine stopped'): void {
    this.state = 'stopped';
    this.message = reason;
    this.resetVerdict();
  }

  resetVerdict(): void {
    this.verdict = 'none';
    this.verdictBefore = 'none';
    this.buildOk = false;
    this.brokenThisCycle = false;
    this.render();
  }

  private setBroken(): void {
    this.verdict = 'broken';
    this.brokenThisCycle = true;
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

    // VS Code only allows the error and warning backgrounds on a status bar entry: green is a text colour.
    this.item.backgroundColor =
      this.verdict === 'broken'
        ? new vscode.ThemeColor('statusBarItem.warningBackground')
        : this.verdict === 'failing'
          ? new vscode.ThemeColor('statusBarItem.errorBackground')
          : undefined;
    this.item.color = this.verdict === 'passing' ? new vscode.ThemeColor('greenline.statusBarPassing') : undefined;
  }

  dispose(): void {
    this.item.dispose();
  }
}
