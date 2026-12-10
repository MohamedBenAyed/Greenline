import { ChildProcess, spawn } from 'child_process';
import * as readline from 'readline';
import * as vscode from 'vscode';
import { ClientMessage, EngineMessage } from './protocol';

/** Spawns `dotnet Greenline.Engine.dll` and exchanges JSON lines with it. */
export class EngineClient implements vscode.Disposable {
  private readonly process: ChildProcess;
  private readonly messages = new vscode.EventEmitter<EngineMessage>();
  private readonly exits = new vscode.EventEmitter<number | null>();
  private disposed = false;

  readonly onMessage = this.messages.event;
  readonly onExit = this.exits.event;

  constructor(dotnet: string, engineDll: string, private readonly output: vscode.OutputChannel) {
    this.process = spawn(dotnet, [engineDll], {
      stdio: ['pipe', 'pipe', 'pipe'],
      env: { ...process.env, DOTNET_NOLOGO: '1', DOTNET_CLI_TELEMETRY_OPTOUT: '1' },
      windowsHide: true,
    });

    const lines = readline.createInterface({ input: this.process.stdout! });
    lines.on('line', (line) => {
      if (!line.trim()) {
        return;
      }
      try {
        this.messages.fire(JSON.parse(line) as EngineMessage);
      } catch {
        this.output.appendLine(line);
      }
    });

    this.process.stderr!.setEncoding('utf8');
    this.process.stderr!.on('data', (chunk: string) => this.output.append(chunk));

    this.process.on('error', (err) => {
      this.output.appendLine(`[Greenline] Could not start engine: ${err.message}`);
      this.exits.fire(null);
    });
    this.process.on('exit', (code) => {
      if (!this.disposed) {
        this.output.appendLine(`[Greenline] Engine exited with code ${code}`);
      }
      this.exits.fire(code);
    });
  }

  send(message: ClientMessage): void {
    const stdin = this.process.stdin;
    if (stdin && stdin.writable) {
      stdin.write(JSON.stringify(message) + '\n');
    }
  }

  dispose(): void {
    if (this.disposed) {
      return;
    }
    this.disposed = true;
    this.send({ type: 'shutdown' });
    this.process.stdin?.end();
    const timer = setTimeout(() => {
      if (this.process.exitCode === null) {
        this.process.kill();
      }
    }, 3000);
    this.process.once('exit', () => clearTimeout(timer));
    this.messages.dispose();
  }
}
