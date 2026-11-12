namespace Fors.LanguageServer.Lsp;

// Full: the server answers textDocument/semanticTokens/full, the whole file
// at once.
internal record SemanticTokensOptions(SemanticTokensLegend Legend, bool Full);

// The names of the token types and modifiers, whose positions the numbers
// in SemanticTokens.Data refer to.
internal record SemanticTokensLegend(string[] TokenTypes, string[] TokenModifiers);
