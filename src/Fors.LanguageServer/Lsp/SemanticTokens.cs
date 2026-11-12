namespace Fors.LanguageServer.Lsp;

// The names to colour, five numbers each: the line (from the previous
// token's), the character (from the previous token's, on the same line),
// the length, the type's index in the legend and the modifiers' bits.
internal record SemanticTokens(int[] Data);
