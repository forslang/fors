namespace Fors.LanguageServer.Lsp;

// PrepareProvider: the server answers textDocument/prepareRename, so the
// editor can say at once that a name can't be renamed.
internal record RenameOptions(bool PrepareProvider);
