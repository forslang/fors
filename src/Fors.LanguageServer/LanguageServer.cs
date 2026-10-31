using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Fors.LanguageServer.Lsp;
using Fors.LanguageServer.Protocol;
using Fors.Syntax;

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
      case "textDocument/hover":
        HandleHover(id, envelope);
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
    var capabilities = new ServerCapabilities(1, new CompletionOptions([".", " "]), HoverProvider: true);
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
          { TextDocument: { Uri: not null } textDocument, Position: { } position, Context: var context })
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

      var before = TextBeforeCursor(fullText, position);

      // A space only asks for completions right after a pipe; Ctrl+Space has
      // no trigger character, so it always gets an answer.
      if (context is { TriggerCharacter: " " } && !before.EndsWith(">> ", StringComparison.Ordinal))
      {
        SendEmptyCompletions();
        return;
      }

      var program = Pipeline.Parse(fullText).Program;
      var result = GetCompletions(before, program);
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

  private void HandleHover(JsonElement id, Envelope envelope)
  {
    try
    {
      if (envelope.Params?.Deserialize(LspJsonContext.Default.TextDocumentPositionParams) is not
          { TextDocument: { Uri: not null } textDocument, Position: { } position })
      {
        _logger.WriteLine("hover: missing or incomplete params");
        SendNoHover();
        return;
      }

      if (!_textDocuments.TryGetValue(textDocument.Uri, out var fullText))
      {
        _logger.WriteLine($"hover: {textDocument.Uri} not opened");
        SendNoHover();
        return;
      }

      var hover = GetHover(fullText, position);
      Send(new Response<Hover?>(id, hover), LspJsonContext.Default.ResponseHover);
    }
    catch (JsonException ex)
    {
      _logger.WriteLine($"hover: parse error ({ex.Message})");
      SendNoHover();
    }

    return;

    void SendNoHover() => Send(new Response<Hover?>(id, null), LspJsonContext.Default.ResponseHover);
  }

  private void Exit()
  {
    _exitCode = _shutdown ? 0 : 1;
  }

  private static string TextBeforeCursor(string text, Lsp.Position position)
  {
    var line = LineAt(text, position.Line);
    return line[..Math.Min(position.Character, line.Length)];
  }

  private static string LineAt(string text, int line)
  {
    var start = 0;
    for (var i = 0; i < line; i++)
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

    return text[start..end].TrimEnd('\r');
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

  private static (string Path, int Start, int End)? PathAtCursor(string line, int character)
  {
    if (character < 0 || character >= line.Length || !IsIdentifierChar(line[character]))
    {
      return null;
    }

    var end = character;
    while (end < line.Length && IsIdentifierChar(line[end]))
    {
      end++;
    }

    var wordStart = character;
    while (wordStart > 0 && IsIdentifierChar(line[wordStart - 1]))
    {
      wordStart--;
    }

    var pathStart = wordStart;
    while (pathStart > 0 && IsPathChar(line[pathStart - 1]))
    {
      pathStart--;
    }

    return (line[pathStart..end], wordStart, end);
  }

  private static bool IsIdentifierChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

  private static bool IsPathChar(char c) => IsIdentifierChar(c) || c == '.';

  private static CompletionItem[] GetCompletions(string before, ProgramNode program)
  {
    if (TryGetUseListModule(before, out var module))
    {
      return
      [
        .. Pipeline.Builtins.Where(b => b.Module == module)
          .Select(BuiltinItem)
      ];
    }

    var path = PathBeforeCursor(before);
    var dot = path.LastIndexOf('.');
    if (dot < 0)
    {
      // After a pipe only a call target can follow, so the other keywords
      // would never be valid there.
      var afterPipe = before[..^path.Length].TrimEnd().EndsWith(">>", StringComparison.Ordinal);
      IEnumerable<string> keywords = afterPipe ? ["for", "then"] : Pipeline.Keywords;

      CompletionItem[] all =
      [
        .. FileNames(program),
        new("std", CompletionItemKind.Module),
        .. Pipeline.Builtins.Where(b => b.Module == null)
          .Select(BuiltinItem),
        .. keywords.Select(k => new CompletionItem(k, CompletionItemKind.Keyword)),
      ];

      return [.. all.Where(i => i.Label.Length > 0).DistinctBy(i => i.Label)];
    }

    var prefix = ResolveAlias(path[..dot], program.Uses);
    var modulePrefix = $"{prefix}.";
    return
    [
      .. Pipeline.Builtins.Where(b => b.Module == prefix)
        .Select(BuiltinItem),
      .. Pipeline.Builtins.Select(b => b.Module)
        .OfType<string>()
        .Where(m => m.StartsWith(modulePrefix, StringComparison.Ordinal))
        .Select(m => m[modulePrefix.Length..].Split('.')[0])
        .Distinct()
        .Select(m => new CompletionItem(m, CompletionItemKind.Module))
    ];
  }

  private static Hover? GetHover(string text, Lsp.Position position)
  {
    var line = LineAt(text, position.Line);
    if (PathAtCursor(line, position.Character) is not { } found)
    {
      return null;
    }

    var program = Pipeline.Parse(text).Program;
    var path = ResolveAlias(found.Path, program.Uses);

    if (HoverMarkdown(path) is not { } markdown)
    {
      return null;
    }

    var range = new Lsp.Range(
      position with { Character = found.Start },
      position with { Character = found.End });
    return new Hover(new MarkupContent(markdown), range);
  }

  private static string? HoverMarkdown(string path)
  {
    var dot = path.LastIndexOf('.');
    var module = dot < 0 ? null : path[..dot];
    var name = path[(dot + 1)..];

    var builtin = Pipeline.Builtins.FirstOrDefault(b => b.Module == module && b.Name == name);
    if (builtin is not null)
    {
      return DeclarationsMarkdown(builtin);
    }

    var info = Pipeline.Modules.FirstOrDefault(m => m.Path == path);
    if (info is null)
    {
      return null;
    }

    return ModuleAndNamespaceMarkdown(info);
  }

  private static string? DeclarationsMarkdown(BuiltinInfo builtin)
  {
    var markupBuilder = new StringBuilder();
    foreach (var declaration in builtin.Declarations)
    {
      if (markupBuilder.Length > 0)
      {
        markupBuilder.Append('\n');
      }

      markupBuilder.Append("```fors\n");
      markupBuilder.Append($"{declaration.Signature}\n");
      markupBuilder.Append("```\n");
      markupBuilder.Append($"{declaration.Documentation}\n");
    }

    if (markupBuilder.Length == 0)
    {
      return null;
    }

    return markupBuilder.ToString();
  }

  private static string ModuleAndNamespaceMarkdown(ModuleInfo info)
  {
    var markupBuilder = new StringBuilder();
    var keyword = info.IsNamespace ? "namespace" : "module";
    markupBuilder.Append("```fors\n");
    markupBuilder.Append($"{keyword} {info.Path}\n");
    markupBuilder.Append("```\n");

    if (info.IsNamespace)
    {
      markupBuilder.Append('\n');

      var prefix = info.Path + ".";
      foreach (var module in Pipeline.Modules)
      {
        if (!module.Path.StartsWith(prefix, StringComparison.Ordinal) ||
            module.Path.IndexOf('.', prefix.Length) >= 0)
        {
          continue;
        }

        var docs = module.Documentation != string.Empty ? $": {module.Documentation.Split('\n')[0]}\n" : "\n";
        markupBuilder.Append($"- `{module.Path}`{docs}");
      }
    }
    else if (info.Documentation != string.Empty)
    {
      markupBuilder.Append('\n');
      markupBuilder.Append(info.Documentation);
    }

    return markupBuilder.ToString();
  }

  private static IEnumerable<CompletionItem> FileNames(ProgramNode program)
  {
    foreach (var use in program.Uses)
    {
      if (use.Items is not null)
      {
        foreach (var item in use.Items)
        {
          yield return new CompletionItem((item.Alias ?? item.Name).Text, CompletionItemKind.Function);
        }

        continue;
      }

      var full = string.Join('.', use.Path.Select(p => p.Text));
      var kind = Pipeline.Builtins.Any(b => b.Module == full)
        ? CompletionItemKind.Module
        : CompletionItemKind.Function;
      yield return new CompletionItem((use.Alias ?? use.Path[^1]).Text, kind);
    }

    foreach (var function in program.Functions)
    {
      yield return new CompletionItem(function.Name, CompletionItemKind.Function);
    }

    foreach (var statement in program.Statements.OfType<BindStatement>())
    {
      yield return new CompletionItem(statement.Name, CompletionItemKind.Variable);
    }
  }

  private static bool TryGetUseListModule(string before, [NotNullWhen(true)] out string? module)
  {
    module = null;
    var line = before.TrimStart();
    if (!line.StartsWith("use ", StringComparison.Ordinal))
    {
      return false;
    }

    var open = line.IndexOf(".{", StringComparison.Ordinal);
    if (open < 0 || line.IndexOf('}', open) >= 0)
    {
      return false;
    }

    module = line["use ".Length..open].Trim();
    return true;
  }

  private static string ResolveAlias(string prefix, IReadOnlyList<UseDeclaration> uses)
  {
    var parts = prefix.Split('.', 2);
    var first = parts[0];

    foreach (var use in uses)
    {
      if (use.Items is not null || (use.Alias ?? use.Path[^1]).Text != first)
      {
        continue;
      }

      var full = string.Join('.', use.Path.Select(p => p.Text));
      if (Pipeline.Builtins.All(b => b.Module != full))
      {
        continue;
      }

      return parts.Length == 2 ? $"{full}.{parts[^1]}" : full;
    }

    return prefix;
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

  private static CompletionItem BuiltinItem(BuiltinInfo builtin)
  {
    var declarationCount = builtin.Declarations.Count;
    if (declarationCount == 0)
    {
      return new CompletionItem(builtin.Name, CompletionItemKind.Function);
    }

    var detail = builtin.Declarations[0].Signature;
    if (declarationCount > 1)
    {
      var suffix = (declarationCount - 1) == 1 ? "overload" : "overloads";
      detail += $" (+{declarationCount - 1} {suffix})";
    }

    var markup = declarationCount == 1
      ? string.Join('\n', builtin.Declarations.Select(d => d.Documentation))
      : DeclarationsMarkdown(builtin);

    return new CompletionItem(builtin.Name, CompletionItemKind.Function, detail,
      markup is null ? null : new MarkupContent(markup));
  }
}
