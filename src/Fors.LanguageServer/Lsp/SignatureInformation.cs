using System.Text.Json.Serialization;

namespace Fors.LanguageServer.Lsp;

internal record SignatureInformation(
  string Label,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  MarkupContent? Documentation,
  ParameterInformation[] Parameters);
