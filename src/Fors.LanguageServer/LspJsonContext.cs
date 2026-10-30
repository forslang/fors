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
[JsonSerializable(typeof(DidChangeTextDocumentParams))]
[JsonSerializable(typeof(DidCloseTextDocumentParams))]
[JsonSerializable(typeof(CompletionParams))]
[JsonSerializable(typeof(Response<CompletionItem[]>))]
internal partial class LspJsonContext : JsonSerializerContext;
