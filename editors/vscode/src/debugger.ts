import {
  debug,
  DebugAdapterDescriptor,
  DebugAdapterExecutable,
  DebugConfiguration,
  DebugConfigurationProvider,
  ExtensionContext,
  ProviderResult,
  window,
} from "vscode";
import { existsSync } from "node:fs";
import path from "node:path";
import { serverPathOf } from "./extension";
import { currentProject, mainOf } from "./tasks";

// The debugger: the language server run with --debug-adapter speaks the
// Debug Adapter Protocol (see Fors.LanguageServer's Debugging.DebugAdapter).
// F5 in a .fors file without a launch.json debugs that file; a launch
// configuration without a program debugs the project's main file, found as
// `fors run` without a file finds it (the project around the open file, else
// the one at a workspace folder's root).
export function registerDebugger(context: ExtensionContext) {
  context.subscriptions.push(
    debug.registerDebugAdapterDescriptorFactory("fors", {
      createDebugAdapterDescriptor(): ProviderResult<DebugAdapterDescriptor> {
        const server = serverPathOf(context);
        // a .dll runs through dotnet, anything else directly
        return server.endsWith(".dll")
          ? new DebugAdapterExecutable("dotnet", [server, "--debug-adapter"])
          : new DebugAdapterExecutable(server, ["--debug-adapter"]);
      },
    }),
    debug.registerDebugConfigurationProvider("fors", new ForsConfigurations()),
  );
}

class ForsConfigurations implements DebugConfigurationProvider {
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
}
