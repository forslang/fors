using System.Text.Json.Serialization;
using Fors.LanguageServer.Lsp;
using Fors.LanguageServer.Protocol;

namespace Fors.LanguageServer;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Envelope))]
[JsonSerializable(typeof(Response<InitializeResult>))]
[JsonSerializable(typeof(Response<NullResult>))]
[JsonSerializable(typeof(ResponseError))]
[JsonSerializable(typeof(DidOpenTextDocumentParams))]
[JsonSerializable(typeof(Notification<PublishDiagnosticsParams>))]
[JsonSerializable(typeof(Notification<LogMessageParams>))]
[JsonSerializable(typeof(DidChangeTextDocumentParams))]
[JsonSerializable(typeof(DidCloseTextDocumentParams))]
[JsonSerializable(typeof(CompletionParams))]
[JsonSerializable(typeof(Response<CompletionItem[]>))]
[JsonSerializable(typeof(TextDocumentPositionParams))]
[JsonSerializable(typeof(Response<Hover?>))]
[JsonSerializable(typeof(Response<Location[]?>))]
[JsonSerializable(typeof(Response<SignatureHelp?>))]
[JsonSerializable(typeof(InlayHintParams))]
[JsonSerializable(typeof(Response<InlayHint[]?>))]
[JsonSerializable(typeof(TextDocumentParams))]
[JsonSerializable(typeof(Response<DocumentSymbol[]?>))]
[JsonSerializable(typeof(Response<SemanticTokens?>))]
[JsonSerializable(typeof(Response<TextEdit[]?>))]
[JsonSerializable(typeof(ReferenceParams))]
[JsonSerializable(typeof(InitializeParams))]
[JsonSerializable(typeof(WorkspaceSymbolParams))]
[JsonSerializable(typeof(Response<SymbolInformation[]?>))]
[JsonSerializable(typeof(CodeActionParams))]
[JsonSerializable(typeof(Response<CodeAction[]?>))]
[JsonSerializable(typeof(Response<CodeLens[]?>))]
[JsonSerializable(typeof(RenameParams))]
[JsonSerializable(typeof(Response<WorkspaceEdit?>))]
[JsonSerializable(typeof(Response<PrepareRenameResult?>))]
internal partial class LspJsonContext : JsonSerializerContext;
