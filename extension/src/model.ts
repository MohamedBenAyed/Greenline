import * as path from 'path';
import * as vscode from 'vscode';
import { StateMessage, TestDto } from './protocol';

export function normalizePath(p: string): string {
  const n = path.normalize(p);
  return process.platform === 'win32' ? n.toLowerCase() : n;
}

export type LineStatus = 'passing' | 'failing' | 'pending' | 'uncovered';

/** passing = green, failing = red, broken = orange (build failed or tests could not run). */
export type Verdict = 'passing' | 'failing' | 'broken' | 'none';

/** Latest snapshot received from the engine. */
export class Model {
  readonly tests = new Map<string, TestDto>();
  /** normalized file → line (1-based) → test ids */
  private readonly covered = new Map<string, Map<number, string[]>>();
  private readonly uncovered = new Map<string, Set<number>>();
  private readonly changed = new vscode.EventEmitter<void>();
  readonly onDidChange = this.changed.event;

  update(state: StateMessage): void {
    this.tests.clear();
    for (const t of state.tests) {
      this.tests.set(t.id, t);
    }

    this.covered.clear();
    this.uncovered.clear();
    const ids = state.coverage.testIds;
    for (const file of state.coverage.files) {
      const key = normalizePath(file.path);
      const lines = new Map<number, string[]>();
      for (const [line, indexes] of file.covered) {
        lines.set(line, indexes.map((i) => ids[i]).filter((id): id is string => !!id));
      }
      this.covered.set(key, lines);
      this.uncovered.set(key, new Set(file.uncovered));
    }
    this.changed.fire();
  }

  clear(): void {
    this.tests.clear();
    this.covered.clear();
    this.uncovered.clear();
    this.changed.fire();
  }

  coveredLines(file: string): Map<number, string[]> | undefined {
    return this.covered.get(normalizePath(file));
  }

  uncoveredLines(file: string): Set<number> | undefined {
    return this.uncovered.get(normalizePath(file));
  }

  testsAt(file: string, line1: number): TestDto[] {
    const ids = this.covered.get(normalizePath(file))?.get(line1) ?? [];
    return ids.map((id) => this.tests.get(id)).filter((t): t is TestDto => !!t);
  }

  statusOf(testIds: string[]): LineStatus {
    let anyRun = false;
    for (const id of testIds) {
      const outcome = this.tests.get(id)?.outcome;
      if (outcome === 'failed' || outcome === 'error') {
        return 'failing';
      }
      if (outcome === 'passed') {
        anyRun = true;
      }
    }
    return anyRun ? 'passing' : 'pending';
  }

  /**
   * Overall result of the known tests. 'error' outcomes only come from a project whose tests could not run
   * (the engine maps TRX errors to 'failed'), so they make the verdict 'broken'.
   */
  verdict(): Verdict {
    let failed = false;
    let passed = false;
    for (const t of this.tests.values()) {
      if (t.outcome === 'error') return 'broken';
      if (t.outcome === 'failed') failed = true;
      else if (t.outcome === 'passed') passed = true;
    }
    return failed ? 'failing' : passed ? 'passing' : 'none';
  }

  /** Passed and failed count test cases, like `dotnet test`. */
  counts(): { passed: number; failed: number; notRun: number; total: number } {
    let passed = 0;
    let failed = 0;
    let notRun = 0;
    for (const t of this.tests.values()) {
      passed += t.cases.passed;
      failed += t.cases.failed;
      if (!t.outcome) notRun++;
    }
    return { passed, failed, notRun, total: this.tests.size };
  }
}
