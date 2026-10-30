namespace Fors.LanguageServer.Lsp;

internal record CompletionContext(int TriggerKind, string? TriggerCharacter);
