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
import { serverPathOf } from "./extension";

// The debugger: the language server run with --debug-adapter speaks the
// Debug Adapter Protocol (see Fors.LanguageServer's Debugging.DebugAdapter).
// F5 in a .fors file without a launch.json debugs that file.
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
      window.showErrorMessage("the launch configuration has no 'program'");
      return undefined;
    }

    return config;
  }
}
