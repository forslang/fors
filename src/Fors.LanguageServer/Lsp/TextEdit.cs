namespace Fors.LanguageServer.Lsp;

// Replaces the text in Range with NewText.
internal record TextEdit(Range Range, string NewText);
