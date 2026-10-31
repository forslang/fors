using System.Text.Json.Serialization;

namespace Fors.LanguageServer.Lsp;

internal record CompletionItem(
  string Label,
  CompletionItemKind Kind,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? Detail = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  MarkupContent? Documentation = null);
