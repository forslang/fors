using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fors.LanguageServer.Protocol;

internal record ResponseError(JsonElement? Id, ErrorResult Error)
{
  [JsonPropertyName("jsonrpc")]
  [JsonPropertyOrder(-1)]
  public string JsonRpc => JsonRpcConstants.Version;
}
