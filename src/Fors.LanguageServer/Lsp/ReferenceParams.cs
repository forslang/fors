namespace Fors.LanguageServer.Lsp;

internal record ReferenceParams(TextDocumentIdentifier TextDocument, Position Position, ReferenceContext? Context);

// IncludeDeclaration: the name's declaration is listed too.
internal record ReferenceContext(bool IncludeDeclaration);
