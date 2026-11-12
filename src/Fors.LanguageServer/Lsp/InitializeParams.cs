namespace Fors.LanguageServer.Lsp;

// The editor's workspace: its folders, or (from older clients) one root.
internal record InitializeParams(string? RootUri, WorkspaceFolder[]? WorkspaceFolders);

internal record WorkspaceFolder(string Uri, string Name);
