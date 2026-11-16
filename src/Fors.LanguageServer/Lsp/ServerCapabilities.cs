namespace Fors.LanguageServer.Lsp;

internal record ServerCapabilities(
  int TextDocumentSync,
  CompletionOptions CompletionProvider,
  bool HoverProvider,
  bool DefinitionProvider,
  SignatureHelpOptions SignatureHelpProvider,
  bool InlayHintProvider,
  bool DocumentSymbolProvider,
  SemanticTokensOptions SemanticTokensProvider,
  bool DocumentFormattingProvider,
  bool ReferencesProvider,
  RenameOptions RenameProvider,
  CodeActionOptions CodeActionProvider,
  bool WorkspaceSymbolProvider,
  bool ImplementationProvider,
  CodeLensOptions CodeLensProvider);
