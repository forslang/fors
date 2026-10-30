namespace Fors.LanguageServer.Lsp;

internal record CompletionParams(TextDocumentIdentifier TextDocument, Position Position, CompletionContext? Context);
