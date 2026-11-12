namespace Fors.LanguageServer.Lsp;

// Edits to several documents at once, by URI.
internal record WorkspaceEdit(Dictionary<string, TextEdit[]> Changes);
