import * as fs from 'fs';
import * as vscode from 'vscode';
import { CoverageDecorations } from './coverageDecorations';
import { EngineClient } from './engineClient';
import { Model } from './model';
import { EngineMessage, TestDto } from './protocol';
import { StatusBar } from './statusBar';
import { TestTree } from './testTree';

const WATCH_GLOB = '**/*.{cs,fs,vb,csproj,fsproj,vbproj,props,targets,sln,slnx,json,config,resx,razor,cshtml,xaml,editorconfig}';
const IGNORED = /[\\/](bin|obj|\.git|\.vs|node_modules|TestResults)[\\/]/i;

let client: EngineClient | undefined;

export function activate(context: vscode.ExtensionContext): void {
  const output = vscode.window.createOutputChannel('Pulse');
  const model = new Model();
  const controller = vscode.tests.createTestController('pulse', 'Pulse');
  const tree = new TestTree(controller, model);
  const decorations = new CoverageDecorations(context, model);
  const status = new StatusBar(model);
  const diagnostics = vscode.languages.createDiagnosticCollection('pulse');
  let autoRun = config().get<boolean>('autoRun', true);

  context.subscriptions.push(output, controller, tree, decorations, status, diagnostics);

  const folder = vscode.workspace.workspaceFolders?.[0];

  // ---- engine lifecycle ---------------------------------------------------------------
  const start = () => {
    if (client) {
      return;
    }
    if (!folder) {
      vscode.window.showWarningMessage('Pulse: open a folder containing a .NET solution first.');
      return;
    }

    const cfg = config();
    const engineDll = cfg.get<string>('enginePath') || context.asAbsolutePath('engine/Pulse.Engine.dll');
    if (!fs.existsSync(engineDll)) {
      status.setStopped('Engine not built');
      vscode.window.showErrorMessage(
        `Pulse: engine not found at ${engineDll}. Run build.ps1 / build.sh in the Pulse folder (it publishes the engine into extension/engine).`,
      );
      return;
    }

    const dotnet = cfg.get<string>('dotnetPath') || 'dotnet';
    output.appendLine(`[Pulse] Starting ${dotnet} ${engineDll}`);
    const engine = new EngineClient(dotnet, engineDll, output);
    client = engine;

    engine.onMessage((message) => handle(message));
    engine.onExit(() => {
      if (client === engine) {
        client = undefined;
        tree.endRun('Engine stopped');
        status.setStopped();
      }
    });

    engine.send({
      type: 'init',
      workspace: folder.uri.fsPath,
      solution: cfg.get<string>('solution') || undefined,
      autoRun,
      impactedOnly: cfg.get<boolean>('runImpactedOnly', true),
      maxParallel: cfg.get<number>('maxParallelProjects', 2),
      debounceMs: cfg.get<number>('debounceMs', 600),
      dotnetPath: dotnet,
      shadowRoot: cfg.get<string>('shadowRoot') || undefined,
    });
    status.setStatus({ type: 'status', state: 'starting', message: 'Starting engine…' });
  };

  const stop = () => {
    const engine = client;
    client = undefined;
    engine?.dispose();
    tree.endRun();
    status.setStopped();
  };

  const handle = (message: EngineMessage) => {
    switch (message.type) {
      case 'status':
        status.setStatus(message);
        if (message.state === 'error') {
          tree.endRun(message.message);
        }
        if (message.state === 'instrumenting') {
          diagnostics.clear();
        }
        break;
      case 'log':
        output.appendLine(message.message);
        break;
      case 'buildFailed': {
        output.appendLine('---- Build failed ----');
        output.appendLine(message.output);
        tree.endRun('Build failed');
        diagnostics.clear();
        const byFile = new Map<string, vscode.Diagnostic[]>();
        for (const e of message.errors) {
          const d = new vscode.Diagnostic(
            new vscode.Range(Math.max(0, e.line - 1), Math.max(0, e.column - 1), Math.max(0, e.line - 1), Math.max(0, e.column - 1) + 1),
            `${e.message} (Pulse build)`,
            vscode.DiagnosticSeverity.Error,
          );
          d.code = e.code;
          d.source = 'Pulse';
          const list = byFile.get(e.file) ?? [];
          list.push(d);
          byFile.set(e.file, list);
        }
        byFile.forEach((list, file) => diagnostics.set(vscode.Uri.file(file), list));
        break;
      }
      case 'runStarted':
        tree.markRunning(message.ids);
        break;
      case 'state':
        model.update(message);
        tree.update(message);
        break;
    }
  };

  // ---- file watching ------------------------------------------------------------------
  if (folder) {
    const watcher = vscode.workspace.createFileSystemWatcher(new vscode.RelativePattern(folder, WATCH_GLOB));
    const changed = (uri: vscode.Uri) => {
      if (!IGNORED.test(uri.fsPath)) {
        client?.send({ type: 'changed' });
      }
    };
    watcher.onDidChange(changed);
    watcher.onDidCreate(changed);
    watcher.onDidDelete(changed);
    context.subscriptions.push(watcher);
  }

  // ---- Test Explorer run profile --------------------------------------------------------
  controller.createRunProfile(
    'Run (Pulse)',
    vscode.TestRunProfileKind.Run,
    (request) => {
      if (!client) {
        start();
      }
      if (!request.include && !request.exclude?.length) {
        client?.send({ type: 'runAll' });
        return;
      }
      const ids = tree.collectIds(request.include, request.exclude);
      if (ids.length) {
        client?.send({ type: 'runTests', ids });
      }
    },
    true,
  );
  controller.refreshHandler = async () => {
    client?.send({ type: 'changed' });
  };

  // ---- commands -----------------------------------------------------------------------
  const goToTest = async (id: string) => {
    const test = model.tests.get(id);
    if (!test?.file) {
      vscode.window.showInformationMessage(`Pulse: no source location for ${id}`);
      return;
    }
    const doc = await vscode.workspace.openTextDocument(vscode.Uri.file(test.file));
    const line = Math.max(0, (test.line ?? 1) - 1);
    await vscode.window.showTextDocument(doc, { selection: new vscode.Range(line, 0, line, 0) });
  };

  const testsUnderCursor = (): TestDto[] | undefined => {
    const editor = vscode.window.activeTextEditor;
    if (!editor) {
      return undefined;
    }
    return model.testsAt(editor.document.uri.fsPath, editor.selection.active.line + 1);
  };

  context.subscriptions.push(
    vscode.commands.registerCommand('pulse.start', start),
    vscode.commands.registerCommand('pulse.stop', stop),
    vscode.commands.registerCommand('pulse.restart', () => {
      stop();
      model.clear();
      setTimeout(start, 500);
    }),
    vscode.commands.registerCommand('pulse.cleanShadowCopy', () => {
      if (!client) {
        vscode.window.showInformationMessage('Pulse: start the engine first.');
        return;
      }
      model.clear();
      client.send({ type: 'clean' });
    }),
    vscode.commands.registerCommand('pulse.runAll', () => {
      if (!client) {
        start();
      }
      client?.send({ type: 'runAll' });
    }),
    vscode.commands.registerCommand('pulse.runTest', (id: string) => client?.send({ type: 'runTests', ids: [id] })),
    vscode.commands.registerCommand('pulse.goToTest', (id: string) => goToTest(id)),
    vscode.commands.registerCommand('pulse.toggleAutoRun', () => {
      autoRun = !autoRun;
      client?.send({ type: 'setAutoRun', value: autoRun });
      vscode.window.setStatusBarMessage(`Pulse: automatic runs ${autoRun ? 'on' : 'paused'}`, 3000);
    }),
    vscode.commands.registerCommand('pulse.toggleCoverage', () => {
      const visible = decorations.toggle();
      vscode.window.setStatusBarMessage(`Pulse: coverage markers ${visible ? 'shown' : 'hidden'}`, 3000);
    }),
    vscode.commands.registerCommand('pulse.showOutput', () => output.show(true)),
    vscode.commands.registerCommand('pulse.showCoveringTests', async () => {
      const tests = testsUnderCursor();
      if (!tests?.length) {
        vscode.window.showInformationMessage('Pulse: no test covers this line.');
        return;
      }
      const picked = await vscode.window.showQuickPick(
        tests.map((t) => ({
          label: `${icon(t)} ${t.className.split('.').pop()}.${t.label}`,
          description: t.durationMs !== undefined ? `${Math.round(t.durationMs ?? 0)} ms` : undefined,
          detail: t.message?.split('\n')[0],
          id: t.id,
        })),
        { title: `${tests.length} test(s) cover this line`, placeHolder: 'Select a test to open it' },
      );
      if (picked) {
        await goToTest(picked.id);
      }
    }),
    vscode.commands.registerCommand('pulse.runCoveringTests', () => {
      const tests = testsUnderCursor();
      if (!tests?.length) {
        vscode.window.showInformationMessage('Pulse: no test covers this line.');
        return;
      }
      client?.send({ type: 'runTests', ids: tests.map((t) => t.id) });
    }),
    vscode.commands.registerCommand('pulse.menu', async () => {
      const items: (vscode.QuickPickItem & { command: string })[] = client
        ? [
            { label: '$(run-all) Run all tests', command: 'pulse.runAll' },
            { label: autoRun ? '$(debug-pause) Pause automatic runs' : '$(play) Resume automatic runs', command: 'pulse.toggleAutoRun' },
            { label: '$(eye) Show / hide coverage markers', command: 'pulse.toggleCoverage' },
            { label: '$(output) Show output', command: 'pulse.showOutput' },
            { label: '$(debug-restart) Restart engine', command: 'pulse.restart' },
            { label: '$(trash) Clean shadow copy and restart', command: 'pulse.cleanShadowCopy' },
            { label: '$(debug-stop) Stop engine', command: 'pulse.stop' },
          ]
        : [
            { label: '$(play) Start engine', command: 'pulse.start' },
            { label: '$(output) Show output', command: 'pulse.showOutput' },
          ];
      const picked = await vscode.window.showQuickPick(items, { title: 'Pulse' });
      if (picked) {
        await vscode.commands.executeCommand(picked.command);
      }
    }),
    vscode.workspace.onDidChangeConfiguration((e) => {
      if (
        client &&
        ['solution', 'runImpactedOnly', 'maxParallelProjects', 'debounceMs', 'dotnetPath', 'enginePath', 'shadowRoot'].some((k) =>
          e.affectsConfiguration(`pulse.${k}`),
        )
      ) {
        vscode.window.showInformationMessage('Pulse settings changed.', 'Restart engine').then((choice) => {
          if (choice) {
            vscode.commands.executeCommand('pulse.restart');
          }
        });
      }
    }),
    { dispose: () => stop() },
  );

  if (config().get<boolean>('autoStart', true)) {
    start();
  } else {
    status.setStopped('Not started (pulse.autoStart is off)');
  }
}

export function deactivate(): void {
  client?.dispose();
  client = undefined;
}

function config(): vscode.WorkspaceConfiguration {
  return vscode.workspace.getConfiguration('pulse');
}

function icon(t: TestDto): string {
  if (t.outcome === 'passed') return '$(pass)';
  if (t.outcome === 'failed' || t.outcome === 'error') return '$(error)';
  return '$(circle-outline)';
}
