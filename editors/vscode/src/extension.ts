import { execFile } from "child_process";
import * as fs from "fs";
import * as os from "os";
import * as path from "path";
import * as vscode from "vscode";
import {
  LanguageClient,
  LanguageClientOptions,
  ServerOptions,
} from "vscode-languageclient/node";

let client: LanguageClient | undefined;

function getHoverSettings() {
  const hoverConfig = vscode.workspace.getConfiguration("maho.hover");
  return {
    showFunctionRuntimeType: hoverConfig.get<boolean>("showFunctionRuntimeType", true),
    parameterTypeVerbosity: hoverConfig.get<string>("parameterTypeVerbosity", "full"),
    returnTypeVerbosity: hoverConfig.get<string>("returnTypeVerbosity", "full"),
  };
}

function resolveMiryoExecutable(): string {
  const config = vscode.workspace.getConfiguration("maho");
  const configured = config.get<string>("miryoPath")?.trim();
  if (configured) {
    return configured;
  }

  const exeName = process.platform === "win32" ? "miryo.exe" : "miryo";

  // Check workspace-local built toolchain (bin/miryo/miryo) first
  for (const folder of vscode.workspace.workspaceFolders ?? []) {
    const localMiryo = path.join(folder.uri.fsPath, "bin", "miryo", exeName);
    if (fs.existsSync(localMiryo)) {
      return localMiryo;
    }
  }

  // Check user installation (~/.maho/bin/miryo)
  const home = process.env.MAHO_HOME || path.join(os.homedir(), ".maho");
  const installedMiryo = path.join(home, "bin", exeName);
  if (fs.existsSync(installedMiryo)) {
    return installedMiryo;
  }

  // Fall back to PATH
  return exeName;
}

async function startClient(): Promise<void> {
  const miryoExe = resolveMiryoExecutable();

  const serverOptions: ServerOptions = {
    run: { command: miryoExe, args: ["ls", "--stdio"] },
    debug: { command: miryoExe, args: ["ls", "--stdio"] },
  };

  const clientOptions: LanguageClientOptions = {
    documentSelector: [{ scheme: "file", language: "maho" }],
    initializationOptions: {
      hover: getHoverSettings(),
    },
    synchronize: {
      fileEvents: [
        vscode.workspace.createFileSystemWatcher("**/*.mh"),
        vscode.workspace.createFileSystemWatcher("**/*.mhpr"),
        vscode.workspace.createFileSystemWatcher("**/*.mrws"),
      ],
    },
  };

  client = new LanguageClient(
    "mahoLanguageServer",
    "Maho Language Server (miryo ls)",
    serverOptions,
    clientOptions
  );

  await client.start();
}

function restartCompilerDaemon(miryoExe: string): Promise<void> {
  return new Promise((resolve) => {
    execFile(miryoExe, ["compiler-server", "restart"], () => resolve());
  });
}

export async function activate(context: vscode.ExtensionContext): Promise<void> {
  await startClient();
  context.subscriptions.push(
    vscode.workspace.onDidChangeConfiguration((e) => {
      if (e.affectsConfiguration("maho.hover") && client) {
        void client.sendNotification("workspace/didChangeConfiguration", {
          settings: { maho: { hover: getHoverSettings() } },
        });
      }
    }),
    vscode.commands.registerCommand("maho.restartServer", async () => {
      const miryoExe = resolveMiryoExecutable();
      if (client) {
        await client.stop();
        client = undefined;
      }
      await restartCompilerDaemon(miryoExe);
      await startClient();
      vscode.window.showInformationMessage("Maho language server restarted.");
    }),
    vscode.commands.registerCommand(
      "maho.showReferences",
      async (
        uriStr: string,
        position: { line: number; character: number },
        locations: Array<{
          uri: string;
          range: {
            start: { line: number; character: number };
            end: { line: number; character: number };
          };
        }>
      ) => {
        if (!uriStr || !position) {
          return;
        }
        const targetUri = vscode.Uri.parse(uriStr);
        const targetPos = new vscode.Position(position.line, position.character);
        const vscodeLocations = (locations ?? []).map(
          (loc) =>
            new vscode.Location(
              vscode.Uri.parse(loc.uri),
              new vscode.Range(
                loc.range.start.line,
                loc.range.start.character,
                loc.range.end.line,
                loc.range.end.character
              )
            )
        );
        await vscode.commands.executeCommand(
          "editor.action.showReferences",
          targetUri,
          targetPos,
          vscodeLocations
        );
      }
    ),
    {
      dispose: () => {
        void client?.stop();
      },
    }
  );
}

export async function deactivate(): Promise<void> {
  if (client) {
    await client.stop();
    client = undefined;
  }
}

