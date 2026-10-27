using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fors.LanguageServer.Protocol;

internal record Response<T>(JsonElement Id, T Result)
{
  [JsonPropertyName("jsonrpc")]
  public string JsonRpc => JsonRpcConstants.Version;
}
