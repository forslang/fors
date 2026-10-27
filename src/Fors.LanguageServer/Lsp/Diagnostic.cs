namespace Fors.LanguageServer.Lsp;

internal record Diagnostic(Range Range, DiagnosticSeverity Severity, string Source, string Message);
