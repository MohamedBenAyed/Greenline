import * as fs from 'fs';
import * as vscode from 'vscode';
import { Model } from './model';
import { StateMessage, TestDto } from './protocol';

const STACK_LOCATION = /(?:in|at)\s+(.+?):line\s+(\d+)/;

/** Mirrors the engine's tests into VS Code's Test Explorer and reports results. */
export class TestTree implements vscode.Disposable {
  private readonly items = new Map<string, vscode.TestItem>();
  private currentRun: vscode.TestRun | undefined;

  constructor(private readonly controller: vscode.TestController, private readonly model: Model) {}

  update(state: StateMessage): void {
    const seen = new Set<string>();

    for (const test of state.tests) {
      const projectId = `project:${test.project}`;
      const project = this.getOrCreate(this.controller.items, projectId, test.project);
      seen.add(projectId);

      const classId = `class:${test.project}:${test.className}`;
      const className = test.className.split('.').pop() ?? test.className;
      const uri = test.file ? vscode.Uri.file(test.file) : undefined;
      const klass = this.getOrCreate(project.children, classId, className, uri);
      klass.description = test.className.includes('.') ? test.className.substring(0, test.className.lastIndexOf('.')) : undefined;
      seen.add(classId);

      let item = klass.children.get(test.id);
      if (item && item.uri?.toString() !== uri?.toString()) {
        klass.children.delete(test.id);
        item = undefined;
      }
      if (!item) {
        item = this.controller.createTestItem(test.id, test.label, uri);
        klass.children.add(item);
      }
      if (test.line) {
        item.range = new vscode.Range(test.line - 1, 0, test.line - 1, 0);
      }
      this.items.set(test.id, item);
      seen.add(test.id);
    }

    this.prune(this.controller.items, seen);
    for (const id of [...this.items.keys()]) {
      if (!seen.has(id)) {
        this.items.delete(id);
      }
    }

    this.reportResults(state.ranIds);
  }

  markRunning(ids: string[]): void {
    this.currentRun?.end();
    const run = this.controller.createTestRun(new vscode.TestRunRequest(), 'Greenline', false);
    for (const id of ids) {
      const item = this.items.get(id);
      if (item) {
        run.started(item);
      }
    }
    this.currentRun = run;
  }

  endRun(note?: string): void {
    if (this.currentRun) {
      if (note) {
        this.currentRun.appendOutput(note.replace(/\r?\n/g, '\r\n') + '\r\n');
      }
      this.currentRun.end();
      this.currentRun = undefined;
    }
  }

  private reportResults(ranIds: string[]): void {
    if (ranIds.length === 0) {
      return;
    }

    const run = this.currentRun ?? this.controller.createTestRun(new vscode.TestRunRequest(), 'Greenline', false);
    this.currentRun = undefined;

    for (const id of ranIds) {
      const item = this.items.get(id);
      const test = this.model.tests.get(id);
      if (!item || !test) {
        continue;
      }
      const duration = test.durationMs ?? undefined;
      if (test.output) {
        run.appendOutput(test.output.replace(/\r?\n/g, '\r\n') + '\r\n', undefined, item);
      }
      switch (test.outcome) {
        case 'passed':
          run.passed(item, duration);
          break;
        case 'failed':
          run.failed(item, this.failureMessage(test), duration);
          break;
        case 'error':
          run.errored(item, this.failureMessage(test), duration);
          break;
        default:
          run.skipped(item);
          break;
      }
    }
    run.end();
  }

  private failureMessage(test: TestDto): vscode.TestMessage {
    const text = [test.message, test.stack].filter(Boolean).join('\n\n') || 'Test failed';
    const message = new vscode.TestMessage(text);
    const location = this.locationFromStack(test.stack) ?? this.testLocation(test);
    if (location) {
      message.location = location;
    }
    return message;
  }

  private locationFromStack(stack?: string): vscode.Location | undefined {
    if (!stack) {
      return undefined;
    }
    for (const line of stack.split(/\r?\n/)) {
      const match = STACK_LOCATION.exec(line);
      if (match && fs.existsSync(match[1])) {
        return new vscode.Location(vscode.Uri.file(match[1]), new vscode.Position(Number(match[2]) - 1, 0));
      }
    }
    return undefined;
  }

  private testLocation(test: TestDto): vscode.Location | undefined {
    if (!test.file || !test.line) {
      return undefined;
    }
    return new vscode.Location(vscode.Uri.file(test.file), new vscode.Position(test.line - 1, 0));
  }

  private getOrCreate(collection: vscode.TestItemCollection, id: string, label: string, uri?: vscode.Uri): vscode.TestItem {
    let item = collection.get(id);
    if (!item) {
      item = this.controller.createTestItem(id, label, uri);
      collection.add(item);
    }
    return item;
  }

  private prune(collection: vscode.TestItemCollection, seen: Set<string>): void {
    const toDelete: string[] = [];
    collection.forEach((item) => {
      if (!seen.has(item.id)) {
        toDelete.push(item.id);
      } else {
        this.prune(item.children, seen);
      }
    });
    for (const id of toDelete) {
      collection.delete(id);
    }
  }

  /** Leaf test ids under the given items (or all tests). */
  collectIds(include: readonly vscode.TestItem[] | undefined, exclude: readonly vscode.TestItem[] | undefined): string[] {
    const excluded = new Set((exclude ?? []).map((i) => i.id));
    const result = new Set<string>();
    const visit = (item: vscode.TestItem) => {
      if (excluded.has(item.id)) {
        return;
      }
      if (item.children.size === 0) {
        if (this.items.has(item.id)) {
          result.add(item.id);
        }
        return;
      }
      item.children.forEach(visit);
    };
    if (include) {
      include.forEach(visit);
    } else {
      this.controller.items.forEach(visit);
    }
    return [...result];
  }

  item(id: string): vscode.TestItem | undefined {
    return this.items.get(id);
  }

  dispose(): void {
    this.currentRun?.end();
  }
}
