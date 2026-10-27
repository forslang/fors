namespace Fors.LanguageServer.Lsp;

internal record PublishDiagnosticsParams(string Uri, Diagnostic[] Diagnostics);
