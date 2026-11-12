namespace Fors.LanguageServer.Lsp;

internal record RenameParams(TextDocumentIdentifier TextDocument, Position Position, string NewName);
