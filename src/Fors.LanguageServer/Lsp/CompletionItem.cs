using System.Text.Json.Serialization;

namespace Fors.LanguageServer.Lsp;

internal record CompletionItem(
  string Label,
  CompletionItemKind Kind,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? Detail = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  MarkupContent? Documentation = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? FilterText = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? InsertText = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  InsertTextFormat? InsertTextFormat = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  CompletionItemLabelDetails? LabelDetails = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? SortText = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  TextEdit[]? AdditionalTextEdits = null);

// Shown after the label, dimmed: the module a name comes from.
internal record CompletionItemLabelDetails(
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? Detail = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  string? Description = null);
