namespace Fors.LanguageServer.Lsp;

// The LSP's kinds of document symbol, with the spec's numbers; only those
// Fors uses.
internal enum SymbolKind
{
  Field = 8,
  Enum = 10,
  Interface = 11,
  Function = 12,
  Variable = 13,
  EnumMember = 22,
  Struct = 23,
  TypeParameter = 26
}
