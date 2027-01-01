// Messages exchanged with Greenline.Engine (one JSON object per line on stdin/stdout).

export type Outcome = 'passed' | 'failed' | 'skipped' | 'error' | null;

export interface TestDto {
  id: string;
  label: string;
  className: string;
  project: string;
  file?: string;
  line?: number; // 1-based
  outcome?: Outcome;
  /** Results of its cases (parameters) in the last run, counted like `dotnet test`. */
  cases: { passed: number; failed: number; skipped: number };
  durationMs?: number;
  message?: string;
  stack?: string;
  output?: string;
}

export interface CoverageFileDto {
  path: string;
  /** [line (1-based), indexes into coverage.testIds] */
  covered: [number, number[]][];
  uncovered: number[];
}

export interface StateMessage {
  type: 'state';
  ranIds: string[];
  tests: TestDto[];
  coverage: { testIds: string[]; files: CoverageFileDto[] };
}

export interface StatusMessage {
  type: 'status';
  state: 'starting' | 'syncing' | 'building' | 'buildFailed' | 'instrumenting' | 'running' | 'idle' | 'paused' | 'error';
  message?: string;
  /** Errors about the shadow copy folder: decides which action the popup offers. */
  code?: 'shadowNotOwned' | 'shadowUnmarked' | 'shadowInUse';
}

export interface BuildFailedMessage {
  type: 'buildFailed';
  errors: { file: string; line: number; column: number; code: string; message: string }[];
  output: string;
}

export interface RunStartedMessage {
  type: 'runStarted';
  ids: string[];
}

/** Sent as soon as one test project finishes with failures, before the other projects are done. */
export interface TestsFailedMessage {
  type: 'testsFailed';
  project: string;
  ids: string[];
  /** Set when the project's tests could not run at all (no result produced). */
  error?: string;
}

/** Files were saved during the cycle: it was stopped without results, and a new one starts. */
export interface CycleCancelledMessage {
  type: 'cycleCancelled';
}

export interface ProblemMessage {
  type: 'problem';
  code: 'noTestProject' | 'sdkMissing' | 'unsupportedProject' | 'trxMissing';
  project?: string;
  message: string;
}

export interface LogMessage {
  type: 'log';
  message: string;
}

export type EngineMessage = StateMessage | StatusMessage | BuildFailedMessage | RunStartedMessage | TestsFailedMessage | CycleCancelledMessage | LogMessage | ProblemMessage;

export type ClientMessage =
  | {
      type: 'init';
      workspace: string;
      solution?: string;
      autoRun: boolean;
      impactedOnly: boolean;
      maxParallel: number;
      debounceMs: number;
      dotnetPath: string;
      shadowRoot?: string;
    }
  | { type: 'changed' }
  | { type: 'runAll' }
  | { type: 'runTests'; ids: string[] }
  | { type: 'setAutoRun'; value: boolean }
  /** force: also delete a folder whose marker is gone (the user agreed). Ignored for a custom greenline.shadowRoot. */
  | { type: 'clean'; force?: boolean }
  | { type: 'shutdown' };
