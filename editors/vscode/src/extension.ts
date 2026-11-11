import { existsSync } from "node:fs";
import path from "node:path";
import { workspace, ExtensionContext, window } from "vscode";
import { LanguageClient } from "vscode-languageclient/node";
import { registerTasks } from "./tasks";

let client: LanguageClient | null = null;

export async function activate(context: ExtensionContext) {
  // Before the server, so running and building work even without it.
  registerTasks(context);

  const serverPath =
    workspace.getConfiguration("fors").get<string>("server.path") ||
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
    );

  if (!existsSync(serverPath)) {
    window.showErrorMessage(
      `server not found at ${serverPath} (build it with 'dotnet build src/Fors.LanguageServer')`,
    );
    return;
  }

  client = new LanguageClient(
    "fors",
    "Fors",
    {
      command: "dotnet",
      args: [serverPath],
    },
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
