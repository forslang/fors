using System.Text.Json.Serialization;

namespace Fors.LanguageServer.Lsp;

// A name in the outline: Range covers its whole declaration, SelectionRange
// its name, which the editor selects when it is picked.
internal record DocumentSymbol(
  string Name,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? Detail,
  SymbolKind Kind,
  Range Range,
  Range SelectionRange,
  DocumentSymbol[] Children);
