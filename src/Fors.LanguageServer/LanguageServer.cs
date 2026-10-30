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

  private bool _shutdown;

  private int? _exitCode;

  private bool _initialized;

  private readonly Dictionary<string, string> _textDocuments = new();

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

    return _exitCode ?? (_shutdown ? 0 : 1);
  }

  private void HandleRequest(JsonElement id, Envelope envelope)
  {
    if (_shutdown)
    {
      var result = new ErrorResult(JsonRpcConstants.ErrorCodes.InvalidRequest, "invalid request");
      var response = new ResponseError(id, result);
      Send(response, LspJsonContext.Default.ResponseError);
      return;
    }

    if (!_initialized && envelope.Method != "initialize")
    {
      var result = new ErrorResult(JsonRpcConstants.ErrorCodes.NotInitialized, "not initialized");
      var response = new ResponseError(id, result);
      Send(response, LspJsonContext.Default.ResponseError);
      return;
    }

    switch (envelope.Method)
    {
      case "initialize":
        Initialize(id);
        break;
      case "shutdown":
        Shutdown(id);
        break;
      case "textDocument/completion":
        Completion(id, envelope);
        break;
      default:
        MethodNotFound(id);
        break;
    }
  }

  private void HandleNotification(Envelope envelope)
  {
    if (!_initialized && envelope.Method != "exit")
    {
      _logger.WriteLine($"dropped {envelope.Method}: not initialized");
      return;
    }

    switch (envelope.Method)
    {
      case "exit":
        Exit();
        break;
      case "textDocument/didOpen":
        DidOpen(envelope);
        break;
      case "textDocument/didChange":
        DidChange(envelope);
        break;
      case "textDocument/didClose":
        DidClose(envelope);
        break;
    }
  }

  private void DidOpen(Envelope envelope)
  {
    try
    {
      if (envelope.Params?.Deserialize(LspJsonContext.Default.DidOpenTextDocumentParams)?.TextDocument is not
          { Uri: not null, Text: not null } textDocument)
      {
        _logger.WriteLine("didOpen: missing or incomplete params");
        return;
      }

      _textDocuments[textDocument.Uri] = textDocument.Text;
      _logger.WriteLine($"didOpen: opened {textDocument.Uri} ({textDocument.Text.Length} chars)");
      Publish(textDocument.Uri, textDocument.Text);
    }
    catch (JsonException ex)
    {
      _logger.WriteLine($"didOpen: parse error ({ex.Message})");
    }
  }

  private void DidChange(Envelope envelope)
  {
    try
    {
      if (envelope.Params?.Deserialize(LspJsonContext.Default.DidChangeTextDocumentParams) is not
          { TextDocument: { Uri: not null } textDocument, ContentChanges: [.., { Text: not null } lastContentChange] })
      {
        _logger.WriteLine("didChange: missing or incomplete params");
        return;
      }

      if (!_textDocuments.ContainsKey(textDocument.Uri))
      {
        _logger.WriteLine($"didChange: ignored {textDocument.Uri}: not opened");
        return;
      }

      _textDocuments[textDocument.Uri] = lastContentChange.Text;
      _logger.WriteLine($"didChange: changed {textDocument.Uri} ({lastContentChange.Text.Length} chars)");
      Publish(textDocument.Uri, lastContentChange.Text);
    }
    catch (JsonException ex)
    {
      _logger.WriteLine($"didChange: parse error ({ex.Message})");
    }
  }

  private void DidClose(Envelope envelope)
  {
    try
    {
      if (envelope.Params?.Deserialize(LspJsonContext.Default.DidCloseTextDocumentParams)?.TextDocument is not
          { Uri: not null } textDocument)
      {
        _logger.WriteLine("didClose: missing or incomplete params");
        return;
      }

      if (!_textDocuments.Remove(textDocument.Uri))
      {
        _logger.WriteLine($"didClose: ignored {textDocument.Uri}: not opened");
        return;
      }

      _logger.WriteLine($"didClose: closed {textDocument.Uri}");
      PublishDiagnostics(textDocument.Uri, []);
    }
    catch (JsonException ex)
    {
      _logger.WriteLine($"didClose: parse error ({ex.Message})");
    }
  }

  private void Publish(string uri, string text)
  {
    var compileResult = Pipeline.Compile(text);
    var diagnostics = compileResult.Diagnostics.Select(DiagnosticsMapper.Map).ToArray();
    PublishDiagnostics(uri, diagnostics);
  }

  private void PublishDiagnostics(string uri, Fors.LanguageServer.Lsp.Diagnostic[] diagnostics)
  {
    var parameters = new PublishDiagnosticsParams(uri, diagnostics);
    var notification = new Notification<PublishDiagnosticsParams>("textDocument/publishDiagnostics", parameters);
    Send(notification, LspJsonContext.Default.NotificationPublishDiagnosticsParams);
  }

  private void Initialize(JsonElement id)
  {
    var capabilities = new ServerCapabilities(1, new CompletionOptions(["."]));
    var result = new InitializeResult(capabilities);
    var response = new Response<InitializeResult>(id, result);
    Send(response, LspJsonContext.Default.ResponseInitializeResult);
    _initialized = true;
  }

  private void Shutdown(JsonElement id)
  {
    var response = new Response<NullResult?>(id, null);
    Send(response, LspJsonContext.Default.ResponseNullResult);
    _shutdown = true;
  }

  private void Completion(JsonElement id, Envelope envelope)
  {
    try
    {
      if (envelope.Params?.Deserialize(LspJsonContext.Default.CompletionParams) is not
          { TextDocument: { Uri: not null } textDocument, Position: { } position })
      {
        _logger.WriteLine("completions: missing or incomplete params");
        SendEmptyCompletions();
        return;
      }

      if (!_textDocuments.TryGetValue(textDocument.Uri, out var fullText))
      {
        _logger.WriteLine($"completions: {textDocument.Uri} not opened");
        SendEmptyCompletions();
        return;
      }

      var result = GetCompletions(TextBeforeCursor(fullText, position));
      Send(new Response<CompletionItem[]>(id, result), LspJsonContext.Default.ResponseCompletionItemArray);
    }
    catch (JsonException ex)
    {
      _logger.WriteLine($"completions: parse error ({ex.Message})");
      SendEmptyCompletions();
    }

    return;

    void SendEmptyCompletions()
    {
      Send(new Response<CompletionItem[]>(id, []), LspJsonContext.Default.ResponseCompletionItemArray);
    }
  }

  private void Exit()
  {
    _exitCode = _shutdown ? 0 : 1;
  }

  private static string TextBeforeCursor(string text, Lsp.Position position)
  {
    var start = 0;
    for (var i = 0; i < position.Line; i++)
    {
      var lineBreak = text.IndexOf('\n', start);
      if (lineBreak < 0)
      {
        return "";
      }

      start = lineBreak + 1;
    }

    var end = text.IndexOf('\n', start);
    if (end < 0)
    {
      end = text.Length;
    }

    return text[start..Math.Min(start + position.Character, end)];
  }

  private static string PathBeforeCursor(string before)
  {
    var start = before.Length;
    while (start > 0 && IsPathChar(before[start - 1]))
    {
      start--;
    }

    return before[start..];
  }

  private static bool IsPathChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '.';

  private static CompletionItem[] GetCompletions(string before)
  {
    var path = PathBeforeCursor(before);
    var dot = path.LastIndexOf('.');
    if (dot < 0)
    {
      return
      [
        new("std", CompletionItemKind.Module),
        .. Pipeline.Builtins.Where(b => b.Module == null)
          .Select(b => new CompletionItem(b.Name, CompletionItemKind.Function)),
        .. Pipeline.Keywords.Select(k => new CompletionItem(k, CompletionItemKind.Keyword)),
      ];
    }

    var prefix = path[..dot];
    var modulePrefix = $"{prefix}.";
    return
    [
      .. Pipeline.Builtins.Where(b => b.Module == prefix)
        .Select(b => new CompletionItem(b.Name, CompletionItemKind.Function)),
      .. Pipeline.Builtins.Select(b => b.Module)
        .OfType<string>()
        .Where(m => m.StartsWith(modulePrefix, StringComparison.Ordinal))
        .Select(m => m[modulePrefix.Length..].Split('.')[0])
        .Distinct()
        .Select(m => new CompletionItem(m, CompletionItemKind.Module))
    ];
  }

  private void MethodNotFound(JsonElement id)
  {
    var result = new ErrorResult(JsonRpcConstants.ErrorCodes.MethodNotFound, "method not found");
    var response = new ResponseError(id, result);
    Send(response, LspJsonContext.Default.ResponseError);
  }

  private void Send<T>(T response, JsonTypeInfo<T> typeInfo)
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
