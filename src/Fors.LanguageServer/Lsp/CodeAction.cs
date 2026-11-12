namespace Fors.LanguageServer.Lsp;

// A quick fix: its title, the problems it solves and its edit.
internal record CodeAction(string Title, string Kind, Diagnostic[] Diagnostics, bool IsPreferred, WorkspaceEdit Edit);

internal record CodeActionParams(TextDocumentIdentifier TextDocument, Range Range);

internal record CodeActionOptions(string[] CodeActionKinds);
