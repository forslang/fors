namespace Fors.LanguageServer.Lsp;

// The name about to be renamed, which the editor selects, and its text.
internal record PrepareRenameResult(Range Range, string Placeholder);
