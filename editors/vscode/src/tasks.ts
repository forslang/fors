import { existsSync, readFileSync } from "node:fs";
import path from "node:path";
import {
  commands,
  ExtensionContext,
  ProcessExecution,
  Task,
  TaskDefinition,
  TaskGroup,
  tasks,
  Uri,
  window,
  workspace,
  WorkspaceFolder,
} from "vscode";

// A Fors task in tasks.json: { "type": "fors", "command": "run" }, with an
// optional file (relative to the workspace folder); without one, the main
// file of the project around the active editor, or of the workspace folder.
interface ForsTaskDefinition extends TaskDefinition {
  command: "run" | "build";
  file?: string;
}

const projectFileName = "fors.project";

// Tasks, the commands behind the run button, and the problem matcher in
// package.json, which reads the CLI's `--error-format short` lines.
export function registerTasks(context: ExtensionContext) {
  context.subscriptions.push(
    tasks.registerTaskProvider("fors", {
      provideTasks: () => provideTasks(context),
      resolveTask: (task) => resolveTask(context, task),
    }),
    commands.registerCommand("fors.runFile", (uri?: Uri) => runFile(context, uri)),
    commands.registerCommand("fors.runProject", () => runProject(context, "run")),
    commands.registerCommand("fors.buildProject", () => runProject(context, "build")),
  );
}

// The CLI, run through dotnet when it is a .dll (the repository's own Debug
// build by default), or directly otherwise. Read for the task's folder, so a
// folder's own settings count in a workspace of several folders.
function cliCommand(context: ExtensionContext, folder: WorkspaceFolder): { command: string; args: string[] } {
  const configured = workspace.getConfiguration("fors", folder.uri).get<string>("cli.path")?.trim();
  const cliPath =
    configured ||
    context.asAbsolutePath(
      path.join("..", "..", "src", "Fors.Cli", "bin", "Debug", "net10.0", "Fors.Cli.dll"),
    );
  return cliPath.endsWith(".dll") ? { command: "dotnet", args: [cliPath] } : { command: cliPath, args: [] };
}

// The nearest fors.project in the file's folder or above, not leaving the
// workspace folder.
function findProject(file: string, folder: WorkspaceFolder): string | undefined {
  const root = folder.uri.fsPath;
  let current = path.dirname(file);
  while (true) {
    const candidate = path.join(current, projectFileName);
    if (existsSync(candidate)) {
      return candidate;
    }

    const parent = path.dirname(current);
    if (current === root || parent === current || !current.startsWith(root)) {
      return undefined;
    }

    current = parent;
  }
}

// The project's main file: its `main: "…"`, or main.fors.
function mainOf(projectFile: string): string {
  const text = readFileSync(projectFile, "utf8");
  return path.join(path.dirname(projectFile), mainField(text) ?? "main.fors");
}

// The text of `main: "…"` in a project file, read as the lexer reads it:
// comments and other strings are skipped, so a `main:` inside them isn't
// taken, and escapes in the text are undone.
export function mainField(text: string): string | undefined {
  const tokens: { kind: "name" | "colon" | "string" | "other"; text: string }[] = [];
  let i = 0;
  while (i < text.length) {
    const c = text.charAt(i);
    if (c === "#") {
      while (i < text.length && text.charAt(i) !== "\n") i++;
    } else if (c === '"') {
      let value = "";
      i++;
      while (i < text.length && text.charAt(i) !== '"' && text.charAt(i) !== "\n") {
        if (text.charAt(i) === "\\" && i + 1 < text.length) {
          const escaped: Record<string, string> = { n: "\n", t: "\t", r: "\r", "\\": "\\", '"': '"', "{": "{", "}": "}" };
          value += escaped[text.charAt(i + 1)] ?? text.charAt(i + 1);
          i += 2;
        } else {
          value += text.charAt(i++);
        }
      }
      i++;
      tokens.push({ kind: "string", text: value });
    } else if (/[A-Za-z_]/.test(c)) {
      let name = "";
      while (i < text.length && /[A-Za-z0-9_]/.test(text.charAt(i))) name += text.charAt(i++);
      tokens.push({ kind: "name", text: name });
    } else if (c === ":") {
      tokens.push({ kind: "colon", text: c });
      i++;
    } else {
      if (!/\s/.test(c)) tokens.push({ kind: "other", text: c });
      i++;
    }
  }

  for (let t = 0; t + 2 < tokens.length; t++) {
    const [name, colon, value] = [tokens[t], tokens[t + 1], tokens[t + 2]];
    if (name?.kind === "name" && name.text === "main" && colon?.kind === "colon" && value?.kind === "string") {
      return value.text;
    }
  }

  return undefined;
}

// The task that runs or builds a file. It runs from the workspace folder
// with the file given, so the CLI finds the file's project and modules from
// the file itself, and every path in an error resolves against the folder.
function forsTask(
  context: ExtensionContext,
  command: "run" | "build",
  file: string,
  folder: WorkspaceFolder,
  definition?: ForsTaskDefinition,
): Task {
  const relative = path.relative(folder.uri.fsPath, file);
  const cli = cliCommand(context, folder);
  const execution = new ProcessExecution(
    cli.command,
    [...cli.args, command, relative, "--error-format", "short"],
    { cwd: folder.uri.fsPath },
  );
  const task = new Task(
    definition ?? { type: "fors", command, file: relative },
    folder,
    `${command} ${relative}`,
    "fors",
    execution,
    "$fors",
  );
  if (command === "build") {
    task.group = TaskGroup.Build;
  }

  return task;
}

function activeForsFile(): string | undefined {
  const document = window.activeTextEditor?.document;
  return document?.languageId === "fors" && document.uri.scheme === "file" ? document.uri.fsPath : undefined;
}

// The project to run: the one around the active editor's file, else the one
// at the root of a workspace folder.
function currentProject(): { projectFile: string; folder: WorkspaceFolder } | undefined {
  const file = activeForsFile();
  if (file) {
    const folder = workspace.getWorkspaceFolder(Uri.file(file));
    const projectFile = folder && findProject(file, folder);
    if (folder && projectFile) {
      return { projectFile, folder };
    }
  }

  for (const folder of workspace.workspaceFolders ?? []) {
    const projectFile = path.join(folder.uri.fsPath, projectFileName);
    if (existsSync(projectFile)) {
      return { projectFile, folder };
    }
  }

  return undefined;
}

function provideTasks(context: ExtensionContext): Task[] {
  const result: Task[] = [];
  const project = currentProject();
  if (project) {
    const main = mainOf(project.projectFile);
    result.push(forsTask(context, "run", main, project.folder), forsTask(context, "build", main, project.folder));
  }

  const file = activeForsFile();
  const folder = file && workspace.getWorkspaceFolder(Uri.file(file));
  if (file && folder && path.basename(file) !== projectFileName && !result.some((t) => t.definition.file === path.relative(folder.uri.fsPath, file))) {
    result.push(forsTask(context, "run", file, folder), forsTask(context, "build", file, folder));
  }

  return result;
}

// A task written in tasks.json: its file, or the current project's main.
function resolveTask(context: ExtensionContext, task: Task): Task | undefined {
  const definition = task.definition as ForsTaskDefinition;
  const folder =
    task.scope && typeof task.scope === "object" ? (task.scope as WorkspaceFolder) : workspace.workspaceFolders?.[0];
  if (!folder || (definition.command !== "run" && definition.command !== "build")) {
    return undefined;
  }

  let file: string | undefined;
  if (definition.file) {
    file = path.resolve(folder.uri.fsPath, definition.file);
  } else {
    const project = currentProject();
    file = project && mainOf(project.projectFile);
  }

  return file ? forsTask(context, definition.command, file, folder, definition) : undefined;
}

async function runFile(context: ExtensionContext, uri?: Uri) {
  const file = uri?.fsPath ?? activeForsFile();
  const folder = file && workspace.getWorkspaceFolder(Uri.file(file));
  if (!file || !folder) {
    window.showErrorMessage("Fors: open a .fors file in a workspace folder to run it");
    return;
  }

  // The project file itself runs the project.
  const target = path.basename(file) === projectFileName ? mainOf(file) : file;
  await tasks.executeTask(forsTask(context, "run", target, folder));
}

async function runProject(context: ExtensionContext, command: "run" | "build") {
  const project = currentProject();
  if (!project) {
    window.showErrorMessage(`Fors: no ${projectFileName} around the open file or in the workspace`);
    return;
  }

  await tasks.executeTask(forsTask(context, command, mainOf(project.projectFile), project.folder));
}
