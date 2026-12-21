import * as vscode from 'vscode';
import { LineStatus, Model } from './model';
import { TestDto } from './protocol';
import { Marker } from './testApi';

const ICONS: Record<LineStatus, string> = {
  passing: 'media/passing.svg',
  failing: 'media/failing.svg',
  pending: 'media/pending.svg',
  uncovered: 'media/uncovered.svg',
};

const RULER: Record<LineStatus, vscode.ThemeColor> = {
  passing: new vscode.ThemeColor('greenline.coveredPassing'),
  failing: new vscode.ThemeColor('greenline.coveredFailing'),
  pending: new vscode.ThemeColor('greenline.uncovered'),
  uncovered: new vscode.ThemeColor('greenline.uncovered'),
};

/** Dots in the gutter: green = covered & passing, red = covered by a failing test, grey = not covered. */
export class CoverageDecorations implements vscode.Disposable {
  private readonly types: Record<LineStatus, vscode.TextEditorDecorationType>;
  private readonly subscriptions: vscode.Disposable[] = [];
  private visible = true;
  /** Set by the automated tests only: receives the markers sent to an editor. */
  onApplied: ((uri: vscode.Uri, markers: Marker[]) => void) | undefined;

  constructor(context: vscode.ExtensionContext, private readonly model: Model) {
    const make = (status: LineStatus) =>
      vscode.window.createTextEditorDecorationType({
        gutterIconPath: context.asAbsolutePath(ICONS[status]),
        gutterIconSize: 'contain',
        overviewRulerColor: status === 'uncovered' || status === 'pending' ? undefined : RULER[status],
        overviewRulerLane: vscode.OverviewRulerLane.Left,
        rangeBehavior: vscode.DecorationRangeBehavior.ClosedClosed,
      });

    this.types = {
      passing: make('passing'),
      failing: make('failing'),
      pending: make('pending'),
      uncovered: make('uncovered'),
    };

    this.subscriptions.push(
      model.onDidChange(() => this.refreshAll()),
      vscode.window.onDidChangeVisibleTextEditors(() => this.refreshAll()),
      vscode.workspace.onDidChangeConfiguration((e) => {
        if (e.affectsConfiguration('greenline.showUncovered')) {
          this.refreshAll();
        }
      }),
    );
  }

  toggle(): boolean {
    this.visible = !this.visible;
    this.refreshAll();
    return this.visible;
  }

  refreshAll(): void {
    for (const editor of vscode.window.visibleTextEditors) {
      this.refresh(editor);
    }
  }

  private refresh(editor: vscode.TextEditor): void {
    const buckets: Record<LineStatus, vscode.DecorationOptions[]> = { passing: [], failing: [], pending: [], uncovered: [] };

    if (this.visible && editor.document.uri.scheme === 'file') {
      const file = editor.document.uri.fsPath;
      const lineCount = editor.document.lineCount;
      const covered = this.model.coveredLines(file);
      covered?.forEach((testIds, line) => {
        if (line < 1 || line > lineCount) {
          return;
        }
        const status = this.model.statusOf(testIds);
        const tests = testIds.map((id) => this.model.tests.get(id)).filter((t): t is TestDto => !!t);
        buckets[status].push({ range: new vscode.Range(line - 1, 0, line - 1, 0), hoverMessage: this.hover(tests) });
      });

      if (vscode.workspace.getConfiguration('greenline').get<boolean>('showUncovered', true)) {
        this.model.uncoveredLines(file)?.forEach((line) => {
          if (line >= 1 && line <= lineCount) {
            buckets.uncovered.push({
              range: new vscode.Range(line - 1, 0, line - 1, 0),
              hoverMessage: new vscode.MarkdownString('**Greenline** — no test executes this line'),
            });
          }
        });
      }
    }

    (Object.keys(this.types) as LineStatus[]).forEach((status) => editor.setDecorations(this.types[status], buckets[status]));

    this.onApplied?.(
      editor.document.uri,
      (Object.keys(buckets) as LineStatus[]).flatMap((status) =>
        buckets[status].map((d) => ({
          line: d.range.start.line + 1,
          status,
          hover: (d.hoverMessage as vscode.MarkdownString).value,
        })),
      ),
    );
  }

  private hover(tests: TestDto[]): vscode.MarkdownString {
    const md = new vscode.MarkdownString(undefined, true);
    // Only our two commands may run from the hover links (not arbitrary command: URIs).
    md.isTrusted = { enabledCommands: ['greenline.goToTest', 'greenline.runTest'] };
    md.appendMarkdown(`**Greenline** — ${tests.length} test${tests.length === 1 ? '' : 's'} cover this line\n\n`);
    const shown = [...tests].sort((a, b) => rank(a) - rank(b)).slice(0, 15);
    for (const t of shown) {
      const icon = t.outcome === 'passed' ? '$(pass)' : t.outcome === 'failed' || t.outcome === 'error' ? '$(error)' : '$(circle-outline)';
      const goTo = `command:greenline.goToTest?${encodeURIComponent(JSON.stringify([t.id]))}`;
      const run = `command:greenline.runTest?${encodeURIComponent(JSON.stringify([t.id]))}`;
      const time = t.durationMs !== undefined && t.durationMs !== null ? ` _${Math.round(t.durationMs)} ms_` : '';
      md.appendMarkdown(`${icon} [${escape(shortName(t))}](${goTo} "Go to test") [$(play)](${run} "Run")${time}\n\n`);
      if ((t.outcome === 'failed' || t.outcome === 'error') && t.message) {
        md.appendMarkdown(`> ${escape(t.message.split(/\r?\n/)[0].slice(0, 200))}\n\n`);
      }
    }
    if (tests.length > shown.length) {
      md.appendMarkdown(`…and ${tests.length - shown.length} more (Ctrl+Alt+T)`);
    }
    return md;
  }

  dispose(): void {
    this.subscriptions.forEach((s) => s.dispose());
    Object.values(this.types).forEach((t) => t.dispose());
  }
}

function rank(t: TestDto): number {
  return t.outcome === 'failed' || t.outcome === 'error' ? 0 : t.outcome === 'passed' ? 2 : 1;
}

function shortName(t: TestDto): string {
  const cls = t.className.split('.').pop() ?? t.className;
  return `${cls}.${t.label}`;
}

function escape(text: string): string {
  return text.replace(/[\\`*_{}[\]()#+\-.!|<>]/g, '\\$&');
}
