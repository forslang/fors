namespace Fors.LanguageServer.Lsp;

// A link shown above a line of code, running a command of the editor's:
// "▶ Run test" above a test.
internal record CodeLens(Range Range, LspCommand Command);

// A command of the editor's, by name, with its arguments.
internal record LspCommand(string Title, string Command, string[] Arguments);

internal record CodeLensOptions(bool ResolveProvider);
