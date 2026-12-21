import * as vscode from 'vscode';
import { Model } from './model';
import { StateMessage } from './protocol';
import { TestTree } from './testTree';

export const CSHARP_DEV_KIT_ID = 'ms-dotnettools.csdevkit';

export type TestExplorerMode = 'auto' | 'on' | 'off';

/**
 * Decides whether Greenline adds its tests to VS Code's Test Explorer.
 * "auto" turns it off when C# Dev Kit is installed, because Dev Kit already lists the
 * same tests and every test would otherwise appear twice.
 */
export function isTestExplorerWanted(mode: TestExplorerMode): boolean {
  if (mode === 'on') {
    return true;
  }
  if (mode === 'off') {
    return false;
  }
  return vscode.extensions.getExtension(CSHARP_DEV_KIT_ID) === undefined;
}

/** Owns the Test Explorer integration and can be switched on and off at runtime. */
export class TestExplorer implements vscode.Disposable {
  private controller: vscode.TestController | undefined;
  private tree: TestTree | undefined;
  private lastState: StateMessage | undefined;

  constructor(
    private readonly model: Model,
    private readonly onRun: (ids: string[] | 'all') => void,
    private readonly onRefresh: () => void,
  ) {}

  get enabled(): boolean {
    return this.controller !== undefined;
  }

  /** Ids of the tests listed in Test Explorer, undefined when Greenline is not in it. */
  listedTests(): string[] | undefined {
    return this.tree?.collectIds(undefined, undefined);
  }

  setEnabled(enabled: boolean): void {
    if (enabled && !this.controller) {
      const controller = vscode.tests.createTestController('greenline', 'Greenline');
      const tree = new TestTree(controller, this.model);
      controller.createRunProfile(
        'Run (Greenline)',
        vscode.TestRunProfileKind.Run,
        (request) => {
          if (!request.include && !request.exclude?.length) {
            this.onRun('all');
            return;
          }
          const ids = tree.collectIds(request.include, request.exclude);
          if (ids.length) {
            this.onRun(ids);
          }
        },
        true,
      );
      controller.refreshHandler = async () => this.onRefresh();
      this.controller = controller;
      this.tree = tree;

      if (this.lastState) {
        // Show the latest known results right away.
        const ranIds = this.lastState.tests.filter((t) => t.outcome).map((t) => t.id);
        tree.update({ ...this.lastState, ranIds });
      }
    } else if (!enabled && this.controller) {
      this.tree?.dispose();
      this.controller.dispose();
      this.tree = undefined;
      this.controller = undefined;
    }
  }

  update(state: StateMessage): void {
    this.lastState = state;
    this.tree?.update(state);
  }

  markRunning(ids: string[]): void {
    this.tree?.markRunning(ids);
  }

  endRun(note?: string): void {
    this.tree?.endRun(note);
  }

  dispose(): void {
    this.setEnabled(false);
  }
}
