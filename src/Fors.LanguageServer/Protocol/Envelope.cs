using System.Text.Json;

namespace Fors.LanguageServer.Protocol;

internal record Envelope(JsonElement? Id, string Method, JsonElement? Params);
