/**
 * What activate() returns when VS Code runs the extension's automated tests (ExtensionMode.Test), undefined otherwise.
 * VS Code has no API to read decorations back, so the tests check what Greenline sent to the editor.
 * Read-only on purpose: tests must act through commands, settings and files, like a user.
 * Keep this file free of imports: the test project compiles it too.
 */
export interface GreenlineTestApi {
  /** Gutter markers last sent to the editor for a file, ordered by line. */
  markers(uri: { toString(): string }): readonly Marker[];
  /** Ids of the tests Greenline lists in Test Explorer, undefined when it does not add itself there. */
  testExplorerTests(): readonly string[] | undefined;
  /** Everything the engine reported so far, to explain a failed test in CI. */
  engineLog(): string;
}

export interface Marker {
  /** 1-based */
  line: number;
  status: 'passing' | 'failing' | 'pending' | 'uncovered';
  /** Markdown source of the hover */
  hover: string;
}
