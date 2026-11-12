namespace Fors.LanguageServer.Lsp;

// The params of a request about a whole document, such as
// textDocument/documentSymbol.
internal record TextDocumentParams(TextDocumentIdentifier TextDocument);
