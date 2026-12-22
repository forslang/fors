import {
  CancellationToken,
  debug,
  DebugAdapterDescriptor,
  DebugAdapterExecutable,
  DebugAdapterInlineImplementation,
  DebugConfiguration,
  DebugConfigurationProvider,
  ExtensionContext,
  ProcessExecution,
  ProviderResult,
  Task,
  TaskExecution,
  TaskRevealKind,
  tasks,
  TaskScope,
  Uri,
  window,
  workspace,
  WorkspaceFolder,
} from "vscode";
import { execFile, execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import { existsSync, mkdirSync } from "node:fs";
import path from "node:path";
import { serverPathOf } from "./extension";
import { LldbDap } from "./lldbDap";
import { cliCommand, currentProject, mainOf } from "./tasks";

// The debugger. By default F5 builds the program natively in debug (with
// debug information, into the extension's storage) and debugs the
// executable with lldb-dap, LLVM's debug adapter: it stops at breakpoints
// in .fors files, steps, and shows the calls and the variables. With
// fors.debugger.engine set to "vm", the language server run with
// --debug-adapter debugs the program on the VM instead (see
// Fors.LanguageServer's Debugging.DebugAdapter).
//
// F5 in a .fors file without a launch.json debugs that file; a launch
// configuration without a program debugs the project's main file, found as
// `fors run` without a file finds it (the project around the open file, else
// the one at a workspace folder's root).
export function registerDebugger(context: ExtensionContext) {
  context.subscriptions.push(
    debug.registerDebugAdapterDescriptorFactory("fors", {
      createDebugAdapterDescriptor(session): ProviderResult<DebugAdapterDescriptor> {
        const adapter = session.configuration.forsAdapter;
        if (typeof adapter === "string") {
          return new DebugAdapterInlineImplementation(new LldbDap(adapter));
        }

        const server = serverPathOf(context);
        // a .dll runs through dotnet, anything else directly
        return server.endsWith(".dll")
          ? new DebugAdapterExecutable("dotnet", [server, "--debug-adapter"])
          : new DebugAdapterExecutable(server, ["--debug-adapter"]);
      },
    }),
    debug.registerDebugConfigurationProvider("fors", new ForsConfigurations(context)),
  );
}

class ForsConfigurations implements DebugConfigurationProvider {
  constructor(private readonly context: ExtensionContext) {}

  // A new launch.json: in a project, debugging its main file first (no
  // program, see resolveDebugConfiguration), then the open file.
  provideDebugConfigurations(): ProviderResult<DebugConfiguration[]> {
    const file: DebugConfiguration = {
      type: "fors",
      request: "launch",
      name: "Debug Fors file",
      program: "${file}",
    };
    return currentProject() ? [{ type: "fors", request: "launch", name: "Debug project" }, file] : [file];
  }

  // Without a launch.json (an empty configuration), the open .fors file.
  resolveDebugConfiguration(_folder: unknown, config: DebugConfiguration): ProviderResult<DebugConfiguration> {
    if (!config.type && !config.request && !config.name) {
      const editor = window.activeTextEditor;
      if (editor?.document.languageId !== "fors") {
        window.showErrorMessage("open a .fors file to debug it");
        return undefined;
      }

      return {
        type: "fors",
        request: "launch",
        name: "Debug Fors file",
        program: editor.document.uri.fsPath,
      };
    }

    if (!config.program) {
      const project = currentProject();
      if (!project) {
        window.showErrorMessage(
          "no fors.project around the open file or in the workspace to find a main file in: set 'program'",
        );
        return undefined;
      }

      const main = mainOf(project.projectFile);
      if (!existsSync(main)) {
        window.showErrorMessage(
          `this project has no ${path.basename(main)}: set 'program', or name the main file with main: in fors.project`,
        );
        return undefined;
      }

      return { ...config, program: main };
    }

    return config;
  }

  // Natively: the program built in debug, and the configuration lldb-dap
  // launches it with; undefined (no session) when the build fails.
  async resolveDebugConfigurationWithSubstitutedVariables(
    folder: WorkspaceFolder | undefined,
    config: DebugConfiguration,
    _token?: CancellationToken,
  ): Promise<DebugConfiguration | undefined> {
    if (workspace.getConfiguration("fors").get<string>("debugger.engine") === "vm") {
      return config;
    }

    const adapter = findLldbDap();
    if (!adapter) {
      window.showErrorMessage(
        "lldb-dap, which debugs a Fors program, wasn't found: install lldb (it comes with LLVM; on macOS with " +
          "Xcode's command line tools), or set fors.debugger.lldbDap to its path",
      );
      return undefined;
    }

    const program = path.resolve(String(config.program));
    folder ??= workspace.getWorkspaceFolder(Uri.file(program));
    const executable = executableFor(this.context, program);
    if (!(await build(this.context, program, executable, folder))) {
      return undefined;
    }

    const environment = await runEnvironment(this.context, program, folder);
    if (!environment) {
      return undefined;
    }

    const stopOnEntry = config.stopOnEntry === true;
    return {
      ...config,
      program: process.platform === "win32" ? executable + ".exe" : executable,
      args: config.args ?? [],
      cwd: config.cwd ?? folder?.uri.fsPath ?? path.dirname(program),
      env: { ...environment, ...(config.env ?? {}) },
      // lldb-dap's would stop before the runtime starts: this stops at the
      // program's first statement, as the VM's debugger does
      stopOnEntry: false,
      // values as Fors prints them (see lldb/fors_lldb.py)
      initCommands: [
        `command script import ${JSON.stringify(this.context.asAbsolutePath(path.join("lldb", "fors_lldb.py")))}`,
        ...(config.initCommands ?? []),
      ],
      preRunCommands: [
        ...(config.preRunCommands ?? []),
        ...(stopOnEntry ? ["breakpoint set --name fors.main --one-shot true"] : []),
      ],
      forsProgram: program,
      forsAdapter: adapter,
    };
  }
}

// The variables `fors run` would give the program (fors.project's run_env
// and env_files, or .env), but those the environment has already, which
// lldb-dap passes on and which win, as they do with `fors run`; undefined
// after showing why they can't be read (a malformed .env, say).
function runEnvironment(
  context: ExtensionContext,
  program: string,
  folder: WorkspaceFolder | undefined,
): Promise<Record<string, string> | undefined> {
  const cli = cliCommand(context, folder);
  return new Promise((resolve) => {
    execFile(
      cli.command,
      [...cli.args, "run", program, "--print-env", "--error-format", "short"],
      { cwd: folder?.uri.fsPath ?? path.dirname(program), maxBuffer: 16 * 1024 * 1024 },
      (error, stdout, stderr) => {
        if (error) {
          window.showErrorMessage(`the program's environment couldn't be read: ${(stderr || error.message).trim()}`);
          resolve(undefined);
          return;
        }

        try {
          const all = JSON.parse(stdout) as Record<string, string>;
          resolve(Object.fromEntries(Object.entries(all).filter(([name]) => process.env[name] === undefined)));
        } catch {
          window.showErrorMessage(`the program's environment couldn't be read: ${stdout.trim()}`);
          resolve(undefined);
        }
      },
    );
  });
}

// lldb-dap: the setting, else on the PATH (as lldb-vscode before LLVM 18),
// else on macOS where Xcode's tools are, and on Windows in LLVM's usual
// folder, which its installer leaves off the PATH unless asked (as fors
// finds clang).
function findLldbDap(): string | undefined {
  const configured = workspace.getConfiguration("fors").get<string>("debugger.lldbDap")?.trim();
  if (configured) {
    return configured;
  }

  const extension = process.platform === "win32" ? ".exe" : "";
  for (const name of ["lldb-dap", "lldb-vscode"]) {
    for (const folder of (process.env.PATH ?? "").split(path.delimiter)) {
      const candidate = path.join(folder, name + extension);
      if (folder && existsSync(candidate)) {
        return candidate;
      }
    }
  }

  if (process.platform === "win32") {
    const installed = path.join(process.env.ProgramFiles ?? "C:\\Program Files", "LLVM", "bin", "lldb-dap.exe");
    return existsSync(installed) ? installed : undefined;
  }

  if (process.platform === "darwin") {
    try {
      return execFileSync("xcrun", ["--find", "lldb-dap"], { encoding: "utf8" }).trim() || undefined;
    } catch {
      return undefined;
    }
  }

  return undefined;
}

// Where the program is built to debug: a folder of its own in the
// extension's storage (named by the program's path), as the program's name.
function executableFor(context: ExtensionContext, program: string): string {
  const storage = (context.storageUri ?? context.globalStorageUri).fsPath;
  const key = createHash("sha256").update(program).digest("hex").slice(0, 16);
  const folder = path.join(storage, "debug", key);
  mkdirSync(folder, { recursive: true });
  return path.join(folder, path.basename(program, path.extname(program)));
}

// Builds the program in debug as a task, so its errors are in the Problems
// panel; whether it built.
async function build(
  context: ExtensionContext,
  program: string,
  executable: string,
  folder: WorkspaceFolder | undefined,
): Promise<boolean> {
  const cli = cliCommand(context, folder);
  const execution = new ProcessExecution(
    cli.command,
    [...cli.args, "build", program, "-c", "debug", "-o", executable, "--error-format", "short"],
    { cwd: folder?.uri.fsPath ?? path.dirname(program) },
  );
  const task = new Task(
    { type: "fors", command: "build", file: program, configuration: "debug" },
    folder ?? TaskScope.Workspace,
    `build ${path.basename(program)} to debug`,
    "fors",
    execution,
    "$fors",
  );
  task.presentationOptions = { reveal: TaskRevealKind.Silent, clear: true };

  // listening before it starts, so a quick build's end isn't missed
  const ended = new Map<TaskExecution, number | undefined>();
  let started: TaskExecution | undefined;
  let done: ((code: number | undefined) => void) | undefined;
  const listener = tasks.onDidEndTaskProcess((e) => {
    if (started && e.execution === started) {
      done?.(e.exitCode);
    } else {
      ended.set(e.execution, e.exitCode);
    }
  });
  try {
    started = await tasks.executeTask(task);
    const code = ended.has(started)
      ? ended.get(started)
      : await new Promise<number | undefined>((resolve) => (done = resolve));
    if (code !== 0) {
      window.showErrorMessage(`${path.basename(program)} didn't build: see the Problems panel or the task's terminal`);
    }

    return code === 0;
  } finally {
    listener.dispose();
  }
}
