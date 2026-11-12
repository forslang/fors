using System.Text.Json.Serialization;

namespace Fors.LanguageServer.Lsp;

internal record WorkspaceSymbolParams(string? Query);

// A name found by workspace/symbol: where it is declared, and the struct or
// enum it belongs to, for a field or a case.
internal record SymbolInformation(
  string Name,
  SymbolKind Kind,
  Location Location,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? ContainerName = null);
