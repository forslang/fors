using System.Text.Json.Serialization;

namespace Fors.LanguageServer.Lsp;

internal record Hover(
  MarkupContent Contents,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  Range? Range);
