import { existsSync } from "node:fs";
import path from "node:path";
import { workspace, ExtensionContext, window } from "vscode";
import { LanguageClient } from "vscode-languageclient/node";
import { registerDebugger } from "./debugger";
import { registerTasks } from "./tasks";

let client: LanguageClient | null = null;

// The language server: the setting, or the build in this repository. The
// debugger runs the same program with --debug-adapter.
export function serverPathOf(context: ExtensionContext): string {
  return (
    workspace.getConfiguration("fors").get<string>("server.path")?.trim() ||
    context.asAbsolutePath(
      path.join(
        "..",
        "..",
        "src",
        "Fors.LanguageServer",
        "bin",
        "Debug",
        "net10.0",
        "Fors.LanguageServer.dll",
      ),
    )
  );
}

export async function activate(context: ExtensionContext) {
  // Before the server, so running, building and debugging work even
  // without it.
  registerTasks(context);
  registerDebugger(context);

  const serverPath = serverPathOf(context);

  // A bare command name (fors-language-server) is found on the PATH when
  // started; only a path can be checked here.
  const isPath = serverPath.includes("/") || serverPath.includes("\\");
  if (isPath && !existsSync(serverPath)) {
    window.showErrorMessage(
      `server not found at ${serverPath} (build it with 'dotnet build src/Fors.LanguageServer')`,
    );
    return;
  }

  // A .dll runs through dotnet; anything else (the apphost next to it, a
  // native AOT build, a command on the PATH) runs directly.
  client = new LanguageClient(
    "fors",
    "Fors",
    serverPath.endsWith(".dll") ? { command: "dotnet", args: [serverPath] } : { command: serverPath },
    {
      documentSelector: [{ scheme: "file", language: "fors" }],
    },
  );

  try {
    await client.start();
  } catch (err) {
    client = null;
    window.showErrorMessage(`server could not start: ${err}`);
  }
}

export function deactivate() {
  return client?.stop();
}
