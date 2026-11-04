namespace Fors.LanguageServer.Lsp;

// PaddingLeft puts a space between the code and the hint.
internal record InlayHint(Position Position, string Label, InlayHintKind Kind, bool PaddingLeft);
