using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Fors.LanguageServer.Lsp;
using Fors.LanguageServer.Protocol;

namespace Fors.LanguageServer;

internal class LanguageServer(MessageTransport transport, TextWriter logger)
{
  private readonly MessageTransport _transport = transport;

  private readonly TextWriter _logger = logger;

  private bool _shutdownReceived;

  private int? _exitCode;

  public int Run()
  {
    while (_exitCode is null && _transport.Read() is { } message)
    {
      _logger.WriteLine(message);

      if (!TryParseEnvelope(message, out var envelope, out var error))
      {
        var response = new ResponseError(envelope?.Id, error);
        Send(response, LspJsonContext.Default.ResponseError);
        continue;
      }

      _logger.WriteLine($"envelope: id={envelope.Id} method={envelope.Method}");
      if (envelope.Id is not { } id)
      {
        HandleNotification(envelope);
        continue;
      }

      HandleRequest(id, envelope);
    }

    return _exitCode ?? (_shutdownReceived ? 0 : 1);
  }

  private void HandleRequest(JsonElement id, Envelope envelope)
  {
    switch (envelope.Method)
    {
      case "initialize":
        Initialize(id);
        break;
      case "shutdown":
        Shutdown(id);
        break;
      default:
        MethodNotFound(id);
        break;
    }
  }

  private void HandleNotification(Envelope envelope)
  {
    switch (envelope.Method)
    {
      case "exit":
        Exit();
        break;
    }
  }

  private void Initialize(JsonElement id)
  {
    var capabilities = new ServerCapabilities(1);
    var result = new InitializeResult(capabilities);
    var response = new Response<InitializeResult>(id, result);
    Send(response, LspJsonContext.Default.ResponseInitializeResult);
  }

  private void Shutdown(JsonElement id)
  {
    var response = new Response<NullResult?>(id, null);
    Send(response, LspJsonContext.Default.ResponseNullResult);
    _shutdownReceived = true;
  }

  private void Exit()
  {
    _exitCode = _shutdownReceived ? 0 : 1;
  }

  private void MethodNotFound(JsonElement id)
  {
    var result = new ErrorResult(JsonRpcConstants.ErrorCodes.MethodNotFound, "method not found");
    var response = new ResponseError(id, result);
    Send(response, LspJsonContext.Default.ResponseError);
  }

  private void Send<T>(T response, JsonTypeInfo<T>  typeInfo)
  {
    _transport.Write(JsonSerializer.Serialize(response, typeInfo));
  }

  private static bool TryParseEnvelope(string message, [NotNullWhen(true)] out Envelope? envelope,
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
}
