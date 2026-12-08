using System.Text.Json;
using Fors.LanguageServer.Protocol;

namespace Fors.LanguageServer;

// Messages are read on a thread of their own into a queue, so before one is
// handled the server sees what came after it. While someone types, the
// editor sends a change per keystroke and asks for highlighting, hints and
// the like after each; answering a request about text a later change has
// replaced, or checking a change the next one replaces, only delays the
// answers that count. So: a request the editor cancelled is answered as
// cancelled, a request about how a document looks is answered as out of
// date when a change to it is waiting, and a change followed by another
// change to the same document updates its text without checking it.
internal partial class LanguageServer
{
  // A message as read: its text and its envelope, or why it isn't one; a
  // read that failed, or the end of the input (Text null).
  private sealed record Incoming(string? Text, Envelope? Envelope, ErrorResult? Error, string? ReadError);

  private readonly Queue<Incoming> _incoming = new();
  private readonly SemaphoreSlim _arrived = new(0);
  private readonly ManualResetEventSlim _readAll = new();
  private bool _reading;

  // For tests, whose input is all there at once: whether the server looks
  // at the messages waiting (otherwise how far the reader got would decide
  // what is skipped), and whether it reads all of them before handling one.
  internal bool LookAhead { get; init; } = true;

  internal bool ReadAllFirst { get; init; }

  // Requests whose answer only shows the document: worth nothing once the
  // document has changed again.
  private static readonly HashSet<string> Views =
  [
    "textDocument/completion", "textDocument/hover", "textDocument/signatureHelp", "textDocument/inlayHint",
    "textDocument/documentSymbol", "textDocument/semanticTokens/full", "textDocument/codeLens",
    "textDocument/codeAction",
  ];

  private void StartReading()
  {
    if (_reading)
    {
      return;
    }

    _reading = true;
    var reader = new Thread(() =>
    {
      while (true)
      {
        Incoming item;
        try
        {
          var text = _transport.Read();
          item = text is null
            ? new Incoming(null, null, null, null)
            : TryParseEnvelope(text, out var envelope, out var error)
              ? new Incoming(text, envelope, null, null)
              : new Incoming(text, envelope, error, null);
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or IOException)
        {
          item = new Incoming(null, null, null, e.Message);
        }

        lock (_incoming)
        {
          _incoming.Enqueue(item);
        }

        _arrived.Release();
        if (item.Text is null)
        {
          _readAll.Set();
          return;
        }
      }
    })
    {
      IsBackground = true,
      Name = "fors-language-server-reader",
    };
    reader.Start();
  }

  // The next message; null at the end of the input or when it isn't framed
  // as messages (the stream can't be read past that).
  private Incoming? Next()
  {
    StartReading();
    if (ReadAllFirst)
    {
      _readAll.Wait();
    }

    _arrived.Wait();
    Incoming item;
    lock (_incoming)
    {
      item = _incoming.Dequeue();
    }

    if (item.ReadError is { } readError)
    {
      Log(Lsp.MessageType.Error, $"can't read the next message: {readError}");
      _broken = true;
      return null;
    }

    return item.Text is null ? null : item;
  }

  private Envelope[] Waiting()
  {
    if (!LookAhead)
    {
      return [];
    }

    lock (_incoming)
    {
      return [.. _incoming.Select(i => i.Envelope).OfType<Envelope>()];
    }
  }

  private static string? DocumentOf(Envelope envelope) =>
    envelope.Params is { ValueKind: JsonValueKind.Object } parameters
    && parameters.TryGetProperty("textDocument", out var document)
    && document.ValueKind == JsonValueKind.Object
    && document.TryGetProperty("uri", out var uri) && uri.ValueKind == JsonValueKind.String
      ? uri.GetString()
      : null;

  private static bool ChangesDocument(Envelope envelope, string uri) =>
    envelope.Method is "textDocument/didChange" or "textDocument/didClose" && DocumentOf(envelope) == uri;

  // Why a request needn't be answered with a result: cancelled by the
  // editor, or about a document a waiting change replaces; null to answer it.
  private ErrorResult? Outdated(JsonElement id, Envelope envelope)
  {
    var waiting = Waiting();
    if (waiting.Length == 0)
    {
      return null;
    }

    var raw = id.GetRawText();
    if (waiting.Any(w => w.Method == "$/cancelRequest"
          && w.Params is { ValueKind: JsonValueKind.Object } p
          && p.TryGetProperty("id", out var cancelled) && cancelled.GetRawText() == raw))
    {
      return new ErrorResult(JsonRpcConstants.ErrorCodes.RequestCancelled, "cancelled");
    }

    return Views.Contains(envelope.Method) && DocumentOf(envelope) is { } uri && waiting.Any(w => ChangesDocument(w, uri))
      ? new ErrorResult(JsonRpcConstants.ErrorCodes.ContentModified, "the document has changed since")
      : null;
  }

  // Whether another change to the document waits, which will be checked
  // instead of this one.
  private bool ChangedAgain(string uri) =>
    Waiting().Any(w => w.Method == "textDocument/didChange" && DocumentOf(w) == uri);
}
