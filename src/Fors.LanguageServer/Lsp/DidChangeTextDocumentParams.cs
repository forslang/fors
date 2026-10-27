namespace Fors.LanguageServer.Lsp;

internal record DidChangeTextDocumentParams(
  VersionedTextDocumentIdentifier TextDocument,
  TextDocumentContentChangeEvent[] ContentChanges);
