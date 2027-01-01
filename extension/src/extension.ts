import * as fs from 'fs';
import * as vscode from 'vscode';
import { CoverageDecorations } from './coverageDecorations';
import { EngineClient } from './engineClient';
import { Model } from './model';
import { checkDotnetSdk, DOTNET_DOWNLOAD_URL, showSdkProblem } from './prerequisites';
import { EngineMessage, StatusMessage, TestDto } from './protocol';
import { StatusBar } from './statusBar';
import { GreenlineTestApi, Marker } from './testApi';
import { isTestExplorerWanted, TestExplorer, TestExplorerMode } from './testExplorer';

const WATCH_GLOB = '**/*.{cs,fs,vb,csproj,fsproj,vbproj,props,targets,sln,slnx,json,config,resx,razor,cshtml,xaml,editorconfig}';
const IGNORED = /[\\/](bin|obj|\.git|\.vs|node_modules|TestResults)[\\/]/i;

let client: EngineClient | undefined;

export function activate(context: vscode.ExtensionContext): GreenlineTestApi | undefined {
  const output = vscode.window.createOutputChannel('Greenline');
  const model = new Model();
  const decorations = new CoverageDecorations(context, model);
  const status = new StatusBar(model);
  const diagnostics = vscode.languages.createDiagnosticCollection('greenline');
  let autoRun = config().get<boolean>('autoRun', true);

  // ---- automated tests only ---------------------------------------------------------------
  const testing = context.extensionMode === vscode.ExtensionMode.Test;
  const appliedMarkers = new Map<string, Marker[]>();
  const engineLog: string[] = [];
  if (testing) {
    decorations.onApplied = (uri, markers) => appliedMarkers.set(uri.toString(), markers.sort((a, b) => a.line - b.line));
  }

  const tree = new TestExplorer(
    model,
    (ids) => {
      if (!client) {
        start();
      }
      client?.send(ids === 'all' ? { type: 'runAll' } : { type: 'runTests', ids });
    },
    () => client?.send({ type: 'changed' }),
  );

  context.subscriptions.push(output, tree, decorations, status, diagnostics);

  // ---- Test Explorer (off by default when C# Dev Kit is installed, to avoid duplicate tests) ----
  const testExplorerMode = () => config().get<TestExplorerMode>('testExplorer', 'auto');
  const syncTestExplorer = () => {
    const mode = testExplorerMode();
    tree.setEnabled(isTestExplorerWanted(mode));
    if (mode === 'auto' && !tree.enabled && !context.globalState.get<boolean>('greenline.devKitNoticeShown')) {
      context.globalState.update('greenline.devKitNoticeShown', true);
      vscode.window
        .showInformationMessage(
          'Greenline: C# Dev Kit is installed, so Greenline does not add its tests to Test Explorer (they would appear twice). ' +
            'Results stay visible in the editor gutter and the status bar.',
          'Show in Test Explorer anyway',
        )
        .then((choice) => {
          if (choice) {
            config().update('testExplorer', 'on', vscode.ConfigurationTarget.Global);
          }
        });
    }
  };
  syncTestExplorer();
  context.subscriptions.push(
    vscode.extensions.onDidChange(() => syncTestExplorer()),
    vscode.workspace.onDidChangeConfiguration((e) => {
      if (e.affectsConfiguration('greenline.testExplorer')) {
        syncTestExplorer();
      }
    }),
  );

  const folder = vscode.workspace.workspaceFolders?.[0];

  // ---- engine lifecycle ---------------------------------------------------------------
  let starting = false;
  const start = async () => {
    if (client || starting) {
      return;
    }
    if (!folder) {
      vscode.window.showWarningMessage('Greenline: open a folder containing a .NET solution first.');
      return;
    }

    const cfg = config();
    const engineDll = cfg.get<string>('enginePath') || context.asAbsolutePath('engine/Greenline.Engine.dll');
    if (!fs.existsSync(engineDll)) {
      status.setStopped('Engine not built');
      vscode.window.showErrorMessage(
        `Greenline: engine not found at ${engineDll}. Run build.ps1 / build.sh in the Greenline folder (it publishes the engine into extension/engine).`,
      );
      return;
    }

    const dotnet = cfg.get<string>('dotnetPath') || 'dotnet';
    starting = true;
    status.setStatus({ type: 'status', state: 'starting', message: 'Checking the .NET SDK…' });
    const sdk = await checkDotnetSdk(dotnet, folder.uri.fsPath);
    starting = false;
    if (!sdk.ok) {
      status.setStopped('.NET SDK missing');
      output.appendLine(`[Greenline] .NET SDK check failed: ${sdk.detail}`);
      void showSdkProblem(sdk);
      return;
    }
    if (client) {
      return;
    }

    output.appendLine(`[Greenline] Starting ${dotnet} ${engineDll}`);
    const engine = new EngineClient(dotnet, engineDll, output);
    client = engine;

    engine.onMessage((message) => handle(message));
    if (testing) {
      engine.onMessage((message) => engineLog.push(describe(message)));
      engine.onExit((code) => engineLog.push(`[exit] ${code}`));
    }
    engine.onExit((code) => {
      if (client === engine) {
        // Not stopped by us: tell the user instead of failing silently.
        client = undefined;
        tree.endRun('Engine stopped');
        status.setStopped('Engine stopped unexpectedly');
        vscode.window
          .showErrorMessage(`Greenline: the engine stopped unexpectedly (exit code ${code ?? 'unknown'}).`, 'Restart', 'Show output')
          .then((choice) => {
            if (choice === 'Restart') {
              vscode.commands.executeCommand('greenline.restart');
            } else if (choice === 'Show output') {
              output.show(true);
            }
          });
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

  const cleanShadowCopy = (force = false) => {
    model.clear();
    status.resetVerdict();
    client?.send({ type: 'clean', force });
  };

  const showError = async (message: StatusMessage) => {
    const repair = message.code === 'shadowUnmarked' ? 'Delete folder and restart' : message.code === 'shadowInUse' ? 'Clean again' : undefined;
    const actions = repair ? [repair, 'Show output'] : ['Show output'];
    const choice = await vscode.window.showErrorMessage(`Greenline: ${message.message ?? 'unexpected error'}`, ...actions);
    if (choice === 'Show output') {
      output.show(true);
    } else if (choice === 'Clean again') {
      cleanShadowCopy();
    } else if (choice === 'Delete folder and restart') {
      const confirmed = await vscode.window.showWarningMessage(
        "Delete Greenline's shadow copy folder?",
        { modal: true, detail: message.message },
        'Delete',
      );
      if (confirmed === 'Delete') {
        cleanShadowCopy(true);
      }
    }
  };

  const handle = (message: EngineMessage) => {
    switch (message.type) {
      case 'status':
        status.setStatus(message);
        if (message.state === 'error') {
          tree.endRun(message.message);
          void showError(message);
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
            `${e.message} (Greenline build)`,
            vscode.DiagnosticSeverity.Error,
          );
          d.code = e.code;
          d.source = 'Greenline';
          const list = byFile.get(e.file) ?? [];
          list.push(d);
          byFile.set(e.file, list);
        }
        byFile.forEach((list, file) => diagnostics.set(vscode.Uri.file(file), list));
        break;
      }
      case 'problem': {
        output.appendLine(`[Greenline] ${message.message}`);
        const actions: string[] =
          message.code === 'sdkMissing'
            ? ['Download .NET', 'Show output']
            : message.code === 'noTestProject'
              ? ['Open settings', 'Show output']
              : ['Show output'];
        const text = `Greenline: ${message.message}`;
        const shown =
          message.code === 'noTestProject'
            ? vscode.window.showInformationMessage(text, ...actions)
            : vscode.window.showWarningMessage(text, ...actions);
        shown.then((choice) => {
          if (choice === 'Download .NET') {
            vscode.env.openExternal(vscode.Uri.parse(DOTNET_DOWNLOAD_URL));
          } else if (choice === 'Open settings') {
            vscode.commands.executeCommand('workbench.action.openSettings', 'greenline.solution');
          } else if (choice === 'Show output') {
            output.show(true);
          }
        });
        break;
      }
      case 'runStarted':
        tree.markRunning(message.ids);
        break;
      case 'cycleCancelled':
        status.cycleCancelled();
        tree.endRun('Cancelled: files were saved during the run');
        break;
      case 'testsFailed':
        status.testsFailed(message);
        output.appendLine(
          message.error
            ? `[Greenline] ${message.project}: tests could not run: ${message.error.split(/\r?\n/)[0]}`
            : `[Greenline] ${message.project}: ${message.ids.length} failing test(s)`,
        );
        break;
      case 'state': {
        model.update(message);
        tree.update(message);
        if (message.ranIds.length > 0) {
          status.runFinished();
        }
        const failed = message.ranIds
          .map((id) => model.tests.get(id))
          .filter((t): t is TestDto => !!t && (t.outcome === 'failed' || t.outcome === 'error'));
        for (const t of failed) {
          output.appendLine(`  ✗ ${t.className}.${t.label}: ${t.message?.split(/\r?\n/)[0] ?? 'failed'}`);
        }
        break;
      }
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

  // ---- commands -----------------------------------------------------------------------
  const goToTest = async (id: string) => {
    const test = model.tests.get(id);
    if (!test?.file) {
      vscode.window.showInformationMessage(`Greenline: no source location for ${id}`);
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
    vscode.commands.registerCommand('greenline.start', start),
    vscode.commands.registerCommand('greenline.stop', stop),
    vscode.commands.registerCommand('greenline.restart', () => {
      stop();
      model.clear();
      setTimeout(start, 500);
    }),
    vscode.commands.registerCommand('greenline.cleanShadowCopy', () => {
      if (!client) {
        vscode.window.showInformationMessage('Greenline: start the engine first.');
        return;
      }
      cleanShadowCopy();
    }),
    vscode.commands.registerCommand('greenline.runAll', () => {
      if (!client) {
        start();
      }
      client?.send({ type: 'runAll' });
    }),
    vscode.commands.registerCommand('greenline.runTest', (id: string) => client?.send({ type: 'runTests', ids: [id] })),
    vscode.commands.registerCommand('greenline.goToTest', (id: string) => goToTest(id)),
    vscode.commands.registerCommand('greenline.toggleAutoRun', () => {
      autoRun = !autoRun;
      client?.send({ type: 'setAutoRun', value: autoRun });
      vscode.window.setStatusBarMessage(`Greenline: automatic runs ${autoRun ? 'on' : 'paused'}`, 3000);
    }),
    vscode.commands.registerCommand('greenline.toggleCoverage', () => {
      const visible = decorations.toggle();
      vscode.window.setStatusBarMessage(`Greenline: coverage markers ${visible ? 'shown' : 'hidden'}`, 3000);
    }),
    vscode.commands.registerCommand('greenline.showOutput', () => output.show(true)),
    vscode.commands.registerCommand('greenline.showCoveringTests', async () => {
      const tests = testsUnderCursor();
      if (!tests?.length) {
        vscode.window.showInformationMessage('Greenline: no test covers this line.');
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
    vscode.commands.registerCommand('greenline.showFailingTests', async () => {
      const failing = [...model.tests.values()].filter((t) => t.outcome === 'failed' || t.outcome === 'error');
      if (!failing.length) {
        vscode.window.showInformationMessage('Greenline: no failing test.');
        return;
      }
      const picked = await vscode.window.showQuickPick(
        failing.map((t) => ({
          label: `$(error) ${t.className.split('.').pop()}.${t.label}`,
          detail: t.message?.split(/\r?\n/)[0],
          id: t.id,
        })),
        { title: `${failing.length} failing test(s)`, placeHolder: 'Select a test to open it', matchOnDetail: true },
      );
      if (picked) {
        await goToTest(picked.id);
      }
    }),
    vscode.commands.registerCommand('greenline.runCoveringTests', () => {
      const tests = testsUnderCursor();
      if (!tests?.length) {
        vscode.window.showInformationMessage('Greenline: no test covers this line.');
        return;
      }
      client?.send({ type: 'runTests', ids: tests.map((t) => t.id) });
    }),
    vscode.commands.registerCommand('greenline.menu', async () => {
      const items: (vscode.QuickPickItem & { command: string })[] = client
        ? [
            { label: '$(run-all) Run all tests', command: 'greenline.runAll' },
            { label: '$(error) Show failing tests', command: 'greenline.showFailingTests' },
            { label: autoRun ? '$(debug-pause) Pause automatic runs' : '$(play) Resume automatic runs', command: 'greenline.toggleAutoRun' },
            { label: '$(eye) Show / hide coverage markers', command: 'greenline.toggleCoverage' },
            { label: '$(output) Show output', command: 'greenline.showOutput' },
            { label: '$(debug-restart) Restart engine', command: 'greenline.restart' },
            { label: '$(trash) Clean shadow copy and restart', command: 'greenline.cleanShadowCopy' },
            { label: '$(debug-stop) Stop engine', command: 'greenline.stop' },
          ]
        : [
            { label: '$(play) Start engine', command: 'greenline.start' },
            { label: '$(output) Show output', command: 'greenline.showOutput' },
          ];
      const picked = await vscode.window.showQuickPick(items, { title: 'Greenline' });
      if (picked) {
        await vscode.commands.executeCommand(picked.command);
      }
    }),
    vscode.workspace.onDidChangeConfiguration((e) => {
      if (
        client &&
        ['solution', 'runImpactedOnly', 'maxParallelProjects', 'debounceMs', 'dotnetPath', 'enginePath', 'shadowRoot'].some((k) =>
          e.affectsConfiguration(`greenline.${k}`),
        )
      ) {
        vscode.window.showInformationMessage('Greenline settings changed.', 'Restart engine').then((choice) => {
          if (choice) {
            vscode.commands.executeCommand('greenline.restart');
          }
        });
      }
    }),
    { dispose: () => stop() },
  );

  if (config().get<boolean>('autoStart', true)) {
    start();
  } else {
    status.setStopped('Not started (greenline.autoStart is off)');
  }

  return testing
    ? {
        markers: (uri) => appliedMarkers.get(uri.toString()) ?? [],
        testExplorerTests: () => tree.listedTests(),
        engineLog: () => engineLog.join('\n'),
      }
    : undefined;
}

export function deactivate(): void {
  client?.dispose();
  client = undefined;
}

function config(): vscode.WorkspaceConfiguration {
  return vscode.workspace.getConfiguration('greenline');
}

/** One log line per engine message, for the automated tests. */
function describe(message: EngineMessage): string {
  switch (message.type) {
    case 'status':
      return `[status] ${message.state} ${message.message ?? ''}`;
    case 'log':
      return message.message;
    case 'problem':
      return `[problem] ${message.code}: ${message.message}`;
    case 'buildFailed':
      return `[buildFailed] ${message.output}`;
    case 'state':
      return `[state] ${message.tests.length} tests, ${message.ranIds.length} ran, ${message.coverage.files.length} files covered`;
    case 'cycleCancelled':
      return '[cycleCancelled]';
    default:
      return `[${message.type}] ${message.ids.length} tests`;
  }
}

function icon(t: TestDto): string {
  if (t.outcome === 'passed') return '$(pass)';
  if (t.outcome === 'failed' || t.outcome === 'error') return '$(error)';
  return '$(circle-outline)';
}
