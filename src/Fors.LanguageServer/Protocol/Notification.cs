using System.Text.Json.Serialization;

namespace Fors.LanguageServer.Protocol;

internal record Notification<T>(string Method, T Params)
{
  [JsonPropertyName("jsonrpc")]
  public string JsonRpc => JsonRpcConstants.Version;
}
