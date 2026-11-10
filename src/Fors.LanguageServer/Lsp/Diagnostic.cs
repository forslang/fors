using System.Text.Json.Serialization;

namespace Fors.LanguageServer.Lsp;

internal record Diagnostic(
  Range Range,
  DiagnosticSeverity Severity,
  string Source,
  string Message,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  DiagnosticRelatedInformation[]? RelatedInformation = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  int[]? Tags = null);

// The LSP's DiagnosticTag values.
internal static class DiagnosticTag
{
  // Code that does nothing, such as an unused name: shown faded.
  public const int Unnecessary = 1;
}

// Another place an error is about; VS Code shows it as a link under the
// error's message.
internal record DiagnosticRelatedInformation(Location Location, string Message);
