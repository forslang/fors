using System.Text.Json.Serialization;

namespace Fors.LanguageServer.Lsp;

internal record Diagnostic(
  Range Range,
  DiagnosticSeverity Severity,
  string Source,
  string Message,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  DiagnosticRelatedInformation[]? RelatedInformation = null);

// Another place an error is about; VS Code shows it as a link under the
// error's message.
internal record DiagnosticRelatedInformation(Location Location, string Message);
