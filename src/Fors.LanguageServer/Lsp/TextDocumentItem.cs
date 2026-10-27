namespace Fors.LanguageServer.Lsp;

internal record TextDocumentItem(string Uri, string LanguageId, int Version, string Text);
