using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Fors.LanguageServer;
using Fors.LanguageServer.Lsp;
using Fors.LanguageServer.Protocol;

var input = Console.OpenStandardInput();
var output = Console.OpenStandardOutput();
var transport = new MessageTransport(input, output);

var shutdownReceived = false;

while (transport.Read() is { } message)
{
  Console.Error.WriteLine(message);

  if (!TryParseEnvelope(message, out var envelope, out var error))
  {
    var response = new ResponseError(envelope?.Id, error);
    transport.Write(JsonSerializer.Serialize(response, LspJsonContext.Default.ResponseError));
    continue;
  }

  Console.Error.WriteLine($"envelope: id={envelope.Id} method={envelope.Method}");
  if (envelope.Id is not { } id)
  {
    switch (envelope.Method)
    {
      case "exit":
      {
        return shutdownReceived ? 0 : 1;
      }
    }

    continue;
  }

  switch (envelope.Method)
  {
    case "initialize":
    {
      var capabilities = new ServerCapabilities(1);
      var result = new InitializeResult(capabilities);
      var response = new Response<InitializeResult>(id, result);
      transport.Write(JsonSerializer.Serialize(response, LspJsonContext.Default.ResponseInitializeResult));
      break;
    }
    case "shutdown":
    {
      var response = new Response<NullResult?>(id, null);
      transport.Write(JsonSerializer.Serialize(response, LspJsonContext.Default.ResponseNullResult));
      shutdownReceived = true;
      break;
    }
    default:
    {
      var result = new ErrorResult(JsonRpcConstants.ErrorCodes.MethodNotFound, "method not found");
      var response = new ResponseError(id, result);
      transport.Write(JsonSerializer.Serialize(response, LspJsonContext.Default.ResponseError));
      break;
    }
  }
}

return shutdownReceived ? 0 : 1;

static bool TryParseEnvelope(string message, [NotNullWhen(true)] out Envelope? envelope,
  [NotNullWhen(false)] out ErrorResult? error)
{
  try
  {
    var result = JsonSerializer.Deserialize(message, LspJsonContext.Default.Envelope);
    if (result?.Method is null)
    {
      error = new ErrorResult(JsonRpcConstants.ErrorCodes.InvalidRequest, "invalid request");
      envelope = result;
      return false;
    }

    error = null;
    envelope = result;
    return true;
  }
  catch (JsonException ex)
  {
    envelope = null;
    error = new ErrorResult(JsonRpcConstants.ErrorCodes.ParseError, $"parse error ({ex.Message})");
    return false;
  }
}
