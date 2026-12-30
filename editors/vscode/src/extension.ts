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
let restartPromise: Promise<void> | undefined;

function getHoverSettings() {
  const hoverConfig = vscode.workspace.getConfiguration("maho.hover");
  return {
    showFunctionRuntimeType: hoverConfig.get<boolean>("showFunctionRuntimeType", true),
    parameterTypeVerbosity: hoverConfig.get<string>("parameterTypeVerbosity", "full"),
    returnTypeVerbosity: hoverConfig.get<string>("returnTypeVerbosity", "full"),
  };
}

function resolveConfiguredMiryoPath(): string | undefined {
  const config = vscode.workspace.getConfiguration("maho");
  const inspected = config.inspect<string>("miryoPath");
  const workspaceValue =
    inspected?.workspaceFolderValue?.trim() || inspected?.workspaceValue?.trim();
  const userValue = inspected?.globalValue?.trim();

  // Only honor workspace-scoped executable paths in trusted workspaces.
  const raw =
    vscode.workspace.isTrusted && workspaceValue ? workspaceValue : userValue;
  if (!raw) {
    return undefined;
  }

  const firstFolder = vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;
  if (firstFolder && raw.includes("${workspaceFolder}")) {
    return raw.replace(/\$\{workspaceFolder\}/g, firstFolder);
  }
  return raw;
}

function resolveMiryoExecutable(): string {
  const configured = resolveConfiguredMiryoPath();
  if (configured) {
    return configured;
  }

  const exeName = process.platform === "win32" ? "miryo.exe" : "miryo";
  const shimName = process.platform === "win32" ? "miryo.cmd" : "miryo";

  // Check user installation ($MIRYO_HOME or ~/.miryo / %LOCALAPPDATA%\Miryo): direct binary first, then shim.
  const defaultMiryoHome =
    process.platform === "win32" && process.env.LOCALAPPDATA
      ? path.join(process.env.LOCALAPPDATA, "Miryo")
      : path.join(os.homedir(), ".miryo");
  const miryoHome = process.env.MIRYO_HOME?.trim() || defaultMiryoHome;
  const installedCandidates = [
    path.join(miryoHome, "miryo", exeName),
    path.join(miryoHome, "shims", shimName),
  ];
  for (const candidate of installedCandidates) {
    if (fs.existsSync(candidate)) {
      return candidate;
    }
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
    execFile(miryoExe, ["compiler-server", "restart"], { timeout: 10000 }, () =>
      resolve()
    );
  });
}

async function performRestart(): Promise<void> {
  const miryoExe = resolveMiryoExecutable();
  const oldClient = client;
  client = undefined;
  if (oldClient) {
    try {
      await oldClient.stop(5000);
    } catch {
      // LanguageClient.stop() already cleans up state and terminates the child
      // process in its finally block on timeout; proceed to restart cleanly.
    }
  }
  await restartCompilerDaemon(miryoExe);
  await startClient();
  vscode.window.showInformationMessage("Maho language server restarted.");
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
      if (restartPromise) {
        await restartPromise;
        return;
      }
      restartPromise = performRestart().finally(() => {
        restartPromise = undefined;
      });
      await restartPromise;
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

