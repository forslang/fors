using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Fors.LanguageServer.Lsp;
using Fors.LanguageServer.Protocol;
using Fors.Syntax;

namespace Fors.LanguageServer;

internal partial class LanguageServer(MessageTransport transport, TextWriter logger)
{
  private readonly MessageTransport _transport = transport;

  private readonly TextWriter _logger = logger;

  private bool _shutdown;

  private int? _exitCode;

  private bool _initialized;

  private readonly Dictionary<string, string> _textDocuments = new();

  public int Run()
  {
    while (_exitCode is null && Next() is { Text: { } message } incoming)
    {
      if (incoming is not { Envelope: { } envelope, Error: null })
      {
        var error = incoming.Error!;
        Log(MessageType.Error, $"{error.Message}: {Shorten(message)}");
        var response = new ResponseError(incoming.Envelope?.Id, error);
        Send(response, LspJsonContext.Default.ResponseError);
        continue;
      }

      // The method and size only: with full sync, a didChange holds the whole
      // file on every keystroke. VS Code's fors.trace.server shows the text.
      var size = Encoding.UTF8.GetByteCount(message);
      Log(MessageType.Log, envelope.Id is { } requestId
        ? $"received {envelope.Method} (id {requestId}, {size} bytes)"
        : $"received {envelope.Method} ({size} bytes)");
      // A bug in handling one message mustn't end the editor's session:
      // it is logged, a request is answered with an error, and the server
      // goes on with the next message.
      try
      {
        if (envelope.Id is not { } id)
        {
          BeforeHandling?.Invoke(envelope.Method);
          HandleNotification(envelope);
          continue;
        }

        if (Outdated(id, envelope) is { } outdated)
        {
          Log(MessageType.Log, $"{envelope.Method} (id {id}): {outdated.Message}");
          Send(new ResponseError(id, outdated), LspJsonContext.Default.ResponseError);
          continue;
        }

        try
        {
          BeforeHandling?.Invoke(envelope.Method);
          HandleRequest(id, envelope);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
          Log(MessageType.Error, $"{envelope.Method} failed: {e}");
          var result = new ErrorResult(JsonRpcConstants.ErrorCodes.InternalError,
            $"internal error in {envelope.Method}: {e.Message}");
          Send(new ResponseError(id, result), LspJsonContext.Default.ResponseError);
        }
      }
      catch (Exception e) when (e is not OutOfMemoryException)
      {
        Log(MessageType.Error, $"{envelope.Method} failed: {e}");
      }
    }

    return _exitCode ?? (_shutdown && !_broken ? 0 : 1);
  }

  // Runs before each message is handled, with its method: for tests, to
  // make handling fail.
  internal Action<string>? BeforeHandling { get; init; }

  // The input broke off mid-message: the server stops with 1 even after a
  // shutdown, since it didn't get its exit.
  private bool _broken;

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
        ReadWorkspace(envelope);
        Initialize(id);
        break;
      case "workspace/symbol":
        HandleWorkspaceSymbol(id, envelope);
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
      case "textDocument/definition":
        HandleDefinition(id, envelope);
        break;
      case "textDocument/signatureHelp":
        HandleSignatureHelp(id, envelope);
        break;
      case "textDocument/inlayHint":
        HandleInlayHint(id, envelope);
        break;
      case "textDocument/documentSymbol":
        HandleDocumentSymbol(id, envelope);
        break;
      case "textDocument/semanticTokens/full":
        HandleSemanticTokens(id, envelope);
        break;
      case "textDocument/formatting":
        HandleFormatting(id, envelope);
        break;
      case "textDocument/references":
        HandleReferences(id, envelope);
        break;
      case "textDocument/implementation":
        HandleImplementation(id, envelope);
        break;
      case "textDocument/codeLens":
        HandleCodeLens(id, envelope);
        break;
      case "textDocument/prepareRename":
        HandlePrepareRename(id, envelope);
        break;
      case "textDocument/rename":
        HandleRename(id, envelope);
        break;
      case "textDocument/codeAction":
        HandleCodeAction(id, envelope);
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
      Log(MessageType.Warning, $"dropped {envelope.Method}: not initialized");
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
        Log(MessageType.Warning, "didOpen: missing or incomplete params");
        return;
      }

      _textDocuments[textDocument.Uri] = textDocument.Text;
      ForgetResults();
      Log(MessageType.Log, $"didOpen: opened {textDocument.Uri} ({textDocument.Text.Length} chars)");
      Publish(textDocument.Uri, textDocument.Text);
      PublishOthers(textDocument.Uri);
    }
    catch (JsonException ex)
    {
      Log(MessageType.Error, $"didOpen: parse error ({ex.Message})");
    }
  }

  private void DidChange(Envelope envelope)
  {
    try
    {
      if (envelope.Params?.Deserialize(LspJsonContext.Default.DidChangeTextDocumentParams) is not
          { TextDocument: { Uri: not null } textDocument, ContentChanges: [.., { Text: not null } lastContentChange] })
      {
        Log(MessageType.Warning, "didChange: missing or incomplete params");
        return;
      }

      if (!_textDocuments.ContainsKey(textDocument.Uri))
      {
        Log(MessageType.Warning, $"didChange: ignored {textDocument.Uri}: not opened");
        return;
      }

      _textDocuments[textDocument.Uri] = lastContentChange.Text;
      ForgetResults();
      Log(MessageType.Log, $"didChange: changed {textDocument.Uri} ({lastContentChange.Text.Length} chars)");
      // the next change is checked instead
      if (ChangedAgain(textDocument.Uri))
      {
        return;
      }

      Publish(textDocument.Uri, lastContentChange.Text);
      PublishOthers(textDocument.Uri);
    }
    catch (JsonException ex)
    {
      Log(MessageType.Error, $"didChange: parse error ({ex.Message})");
    }
  }

  private void DidClose(Envelope envelope)
  {
    try
    {
      if (envelope.Params?.Deserialize(LspJsonContext.Default.DidCloseTextDocumentParams)?.TextDocument is not
          { Uri: not null } textDocument)
      {
        Log(MessageType.Warning, "didClose: missing or incomplete params");
        return;
      }

      if (!_textDocuments.Remove(textDocument.Uri))
      {
        Log(MessageType.Warning, $"didClose: ignored {textDocument.Uri}: not opened");
        return;
      }

      ForgetResults();
      Log(MessageType.Log, $"didClose: closed {textDocument.Uri}");
      PublishDiagnostics(textDocument.Uri, []);
      // Files using it saw its unsaved text, and now see what is on disk.
      PublishOthers(textDocument.Uri);
    }
    catch (JsonException ex)
    {
      Log(MessageType.Error, $"didClose: parse error ({ex.Message})");
    }
  }

  private void Publish(string uri, string text)
  {
    // A project file is checked as one, not compiled as a program.
    if (IsProjectFile(uri))
    {
      PublishDiagnostics(uri, [.. Pipeline.ReadProject(text).Diagnostics.Select(d => DiagnosticsMapper.Map(d, uri))]);
      return;
    }

    var path = PathOf(uri);
    // comptime code isn't run on every change
    var compileResult = CompileOnce(uri, text);
    var all = compileResult.Diagnostics.Concat(compileResult.Warnings).ToList();

    // An error in a module the file uses is shown at the file's `use`, with
    // the place itself as related information; the module's own warnings
    // show when it is opened.
    var program = Pipeline.Parse(text).Program;
    var fromModules = all
      .Where(d => d.File is not null && d.Severity == Fors.DiagnosticSeverity.Error)
      .GroupBy(d => d.File!)
      .Select(g => ModuleErrors(g.Key, [.. g], program, path));
    var diagnostics = all
      .Where(d => d.File is null)
      .OrderBy(d => d.Span.Start.Index)
      .Select(d => DiagnosticsMapper.Map(d, uri))
      .Concat(fromModules)
      .ToArray();
    PublishDiagnostics(uri, diagnostics);
  }

  // A change to one file can change what the files using it see, so every
  // other open file that uses a module of the program's own is checked
  // again.
  private void PublishOthers(string uri)
  {
    foreach (var (other, text) in _textDocuments.ToList())
    {
      if (other != uri && !IsProjectFile(other)
                       && Pipeline.Parse(text).Program.Uses.Any(u => u.Path.Count > 0 && u.Path[0].Text != "std"))
      {
        Publish(other, text);
      }
    }
  }

  // One error at the `use` that leads to a module with errors: the first
  // `use` whose path starts with the module's, or else the first of the
  // file's own modules.
  private static Fors.LanguageServer.Lsp.Diagnostic ModuleErrors(string file, List<Fors.Diagnostic> errors,
    ProgramNode program, string? path)
  {
    var root = path is null ? null : Pipeline.ModuleRoot(path);
    var module = root is null
      ? Path.GetFileNameWithoutExtension(file)
      : Path.ChangeExtension(Path.GetRelativePath(root, file), null).Replace(Path.DirectorySeparatorChar, '.');
    var uses = program.Uses.Where(u => u.Path.Count > 0 && u.Path[0].Text != "std").ToList();
    var use = uses.FirstOrDefault(u =>
                string.Join('.', u.Path.Select(p => p.Text)) is var written
                && (written == module || written.StartsWith(module + ".", StringComparison.Ordinal)))
              ?? uses.FirstOrDefault();
    var span = use is null ? Span.Empty(new Fors.Position(0, 1, 1)) : Span.Join(use.Path[0].Span, use.Path[^1].Span);
    var first = errors[0];
    var more = errors.Count > 1 ? $" (and {errors.Count - 1} more)" : "";
    var shown = root is null ? Path.GetFileName(file) : Path.GetRelativePath(root, file);
    var at = new Fors.Diagnostic($"{shown} has an error: {first.MessageWithHint}{more}", span,
      Related: [.. errors.Select(e => new DiagnosticLabel(e.Span, e.Message))]);
    return DiagnosticsMapper.Map(at, "");
  }

  // A file's path, or null for a uri that isn't a file or names no file
  // (`file:///`, or a NUL in it).
  private static string? PathOf(string uri) =>
    DiagnosticsMapper.FilePath(uri) is { } path && !path.Contains('\0') && Path.GetFileName(path) != ""
      ? path
      : null;

  // The editor's text of an open file, which may not be saved yet.
  private string? ReadOpen(string file)
  {
    foreach (var (uri, text) in _textDocuments)
    {
      if (PathOf(uri) == file)
      {
        return text;
      }
    }

    return null;
  }

  // The request being answered, whose file's modules the analysis uses.
  private string? _requestUri;

  // What `use pkg.csv.` can go on with: the pub names of the package's lib
  // file (or of a module it passes on, `pkg.http.client.`), and the modules
  // it passes on. The line being typed loads nothing yet, so the package is
  // looked at through a file of its own that uses it.
  private CompletionItem[] PackageMembers(string path)
  {
    if (_requestUri is null || PathOf(_requestUri) is not { } document)
    {
      return [];
    }

    var probe = AnalyzeOnce($"use {path}\n", document);
    var name = path.Split('.')[^1];
    return
    [
      .. probe.ModuleMembers.Where(m => m.Prefix == name && m.Kind != SymbolKind.Case)
        .Select(MemberItem).DistinctBy(i => i.Label),
      .. probe.ModuleMembers.Select(m => m.Prefix)
        .Where(p => p.StartsWith($"{name}.", StringComparison.Ordinal))
        .Select(p => p[(name.Length + 1)..].Split('.')[0])
        .Distinct()
        .Select(m => new CompletionItem(m, CompletionItemKind.Module)),
    ];
  }

  // The packages the project of the document asked about has fetched, from
  // its fors.lock.
  private IReadOnlyList<string> PackageNames() =>
    _requestUri is not null && PathOf(_requestUri) is { } path
      ? Pipeline.PackageNames(Pipeline.ModuleRoot(path))
      : [];

  // A project file is analysed as one: Project and its fields.
  private AnalysisResult Analyze(string text) =>
    _requestUri is not null && IsProjectFile(_requestUri)
      ? AnalyzeOnce(text, null, project: true)
      : AnalyzeOnce(text, _requestUri is null ? null : PathOf(_requestUri));

  private static bool IsProjectFile(string uri) =>
    uri.EndsWith("/" + Pipeline.ProjectFileName, StringComparison.Ordinal);

  // A standard library file, opened through go-to-definition or edited,
  // may declare natives; the library decides which files those are.
  private static SourceKind SourceKindOf(string uri) =>
    DiagnosticsMapper.FilePath(uri) is { } path && Pipeline.IsStandardLibraryFile(path)
      ? SourceKind.StandardLibrary
      : SourceKind.Program;

  // Once initialize is answered, log lines go to the client as
  // window/logMessage, so the editor shows each with its level. Before
  // that, the protocol allows the server no notifications, so they go to
  // stderr, which VS Code shows as errors whatever they say.
  private void Log(MessageType type, string message)
  {
    if (!_initialized)
    {
      _logger.WriteLine($"[{type.ToString().ToLowerInvariant()}] {message}");
      return;
    }

    var notification = new Notification<LogMessageParams>("window/logMessage", new LogMessageParams(type, message));
    Send(notification, LspJsonContext.Default.NotificationLogMessageParams);
  }

  // A message that isn't JSON is logged as it came, cut short in case it is
  // a whole file.
  private static string Shorten(string message) =>
    message.Length <= 200 ? message : $"{message[..200]}… ({message.Length} chars)";

  private void PublishDiagnostics(string uri, Fors.LanguageServer.Lsp.Diagnostic[] diagnostics)
  {
    var parameters = new PublishDiagnosticsParams(uri, diagnostics);
    var notification = new Notification<PublishDiagnosticsParams>("textDocument/publishDiagnostics", parameters);
    Send(notification, LspJsonContext.Default.NotificationPublishDiagnosticsParams);
  }

  private void Initialize(JsonElement id)
  {
    var capabilities = new ServerCapabilities(
      1,
      new CompletionOptions([".", " "]),
      HoverProvider: true,
      DefinitionProvider: true,
      new SignatureHelpOptions(["(", ","]),
      InlayHintProvider: true,
      DocumentSymbolProvider: true,
      new SemanticTokensOptions(new SemanticTokensLegend(TokenTypes, TokenModifiers), Full: true),
      DocumentFormattingProvider: true,
      ReferencesProvider: true,
      new RenameOptions(PrepareProvider: true),
      new CodeActionOptions(["quickfix"]),
      WorkspaceSymbolProvider: true,
      ImplementationProvider: true,
      new CodeLensOptions(ResolveProvider: false));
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
        Log(MessageType.Warning, "completions: missing or incomplete params");
        SendEmptyCompletions();
        return;
      }

      if (!_textDocuments.TryGetValue(textDocument.Uri, out var fullText))
      {
        Log(MessageType.Warning, $"completions: {textDocument.Uri} not opened");
        SendEmptyCompletions();
        return;
      }

      _requestUri = textDocument.Uri;
      var before = TextBeforeCursor(fullText, position);

      // A space only asks for completions right after a pipe; Ctrl+Space has
      // no trigger character, so it always gets an answer.
      if (context is { TriggerCharacter: " " } && !before.EndsWith(">> ", StringComparison.Ordinal))
      {
        SendEmptyCompletions();
        return;
      }

      var program = Pipeline.Parse(fullText).Program;
      var result = GetCompletions(before, program, fullText, OffsetAt(fullText, position));
      Send(new Response<CompletionItem[]>(id, result), LspJsonContext.Default.ResponseCompletionItemArray);
    }
    catch (JsonException ex)
    {
      Log(MessageType.Error, $"completions: parse error ({ex.Message})");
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
    var hover = TryGetPositionRequest(envelope, "hover", out _, out var text, out var position)
      ? GetHover(text, position)
      : null;
    Send(new Response<Hover?>(id, hover), LspJsonContext.Default.ResponseHover);
  }

  private void HandleDefinition(JsonElement id, Envelope envelope)
  {
    var locations = TryGetPositionRequest(envelope, "definition", out var uri, out var text, out var position)
      ? GetDefinition(uri, text, position)
      : null;
    Send(new Response<Location[]?>(id, locations), LspJsonContext.Default.ResponseLocationArray);
  }

  private void HandleSignatureHelp(JsonElement id, Envelope envelope)
  {
    var help = TryGetPositionRequest(envelope, "signatureHelp", out _, out var text, out var position)
      ? GetSignatureHelp(text, position)
      : null;
    Send(new Response<SignatureHelp?>(id, help), LspJsonContext.Default.ResponseSignatureHelp);
  }

  private void HandleDocumentSymbol(JsonElement id, Envelope envelope)
  {
    var symbols = TryGetDocumentRequest(envelope, "documentSymbol", out var text)
      ? GetDocumentSymbols(text)
      : null;
    Send(new Response<DocumentSymbol[]?>(id, symbols), LspJsonContext.Default.ResponseDocumentSymbolArray);
  }

  private void HandleCodeLens(JsonElement id, Envelope envelope)
  {
    var lenses = TryGetDocumentRequest(envelope, "codeLens", out var text)
      ? GetCodeLenses(_requestUri!, text)
      : null;
    Send(new Response<CodeLens[]?>(id, lenses), LspJsonContext.Default.ResponseCodeLensArray);
  }

  // "▶ Run test" above each test, and "▶ Run all tests" above the first,
  // running the editor's commands fors.runTest (the document's uri and the
  // test's name) and fors.runTests (the uri); a project file has none.
  internal const string RunTestCommand = "fors.runTest";

  internal const string RunTestsCommand = "fors.runTests";

  private static CodeLens[] GetCodeLenses(string uri, string text)
  {
    if (IsProjectFile(uri))
    {
      return [];
    }

    var tests = Pipeline.Parse(text).Program.Tests.Where(t => t.Name.Trim() != "").ToList();
    var lenses = new List<CodeLens>();
    for (var i = 0; i < tests.Count; i++)
    {
      var line = ToRange(new Span(tests[i].Span.Start, tests[i].NameSpan.End));
      if (i == 0 && tests.Count > 1)
      {
        lenses.Add(new CodeLens(line, new LspCommand("▶ Run all tests", RunTestsCommand, [uri])));
      }

      lenses.Add(new CodeLens(line, new LspCommand("▶ Run test", RunTestCommand, [uri, tests[i].Name])));
    }

    return [.. lenses];
  }

  // The outline: the file's top-level functions, structs with their fields,
  // enums with their cases, and variables, as the library lists them.
  private DocumentSymbol[] GetDocumentSymbols(string text) => [.. Analyze(text).Outline.Select(DocumentSymbolFor)];

  private static DocumentSymbol DocumentSymbolFor(OutlineItem item) =>
    new(
      item.Name,
      item.Detail == "" ? null : item.Detail,
      LspKind(item.Kind),
      ToRange(item.Span),
      ToRange(item.NameSpan),
      [.. item.Children.Select(DocumentSymbolFor)]);

  private static Lsp.SymbolKind LspKind(SymbolKind kind) =>
    kind switch
    {
      SymbolKind.Function => Lsp.SymbolKind.Function,
      SymbolKind.Struct => Lsp.SymbolKind.Struct,
      SymbolKind.Field => Lsp.SymbolKind.Field,
      SymbolKind.Enum => Lsp.SymbolKind.Enum,
      SymbolKind.Case => Lsp.SymbolKind.EnumMember,
      SymbolKind.Trait => Lsp.SymbolKind.Interface,
      SymbolKind.TypeAlias => Lsp.SymbolKind.TypeParameter,
      _ => Lsp.SymbolKind.Variable,
    };

  // The workspace's folders, from initialize: where workspace/symbol looks.
  private readonly List<string> _workspaceFolders = [];

  private void ReadWorkspace(Envelope envelope)
  {
    try
    {
      if (envelope.Params?.Deserialize(LspJsonContext.Default.InitializeParams) is not { } parameters)
      {
        return;
      }

      // read from JSON, so a folder's uri may be missing despite its type
      string?[] uris = parameters.WorkspaceFolders is { } folders
        ? [.. folders.Select(f => f?.Uri)]
        : [parameters.RootUri];
      _workspaceFolders.AddRange(uris.OfType<string>().Select(PathOf).OfType<string>());
    }
    catch (JsonException ex)
    {
      Log(MessageType.Error, $"initialize: parse error ({ex.Message})");
    }
  }

  // workspace/symbol (Ctrl+T in VS Code): the outline of every Fors file in
  // the workspace's folders and in the projects of the open files, each
  // name matching the query as VS Code matches (its letters in order,
  // ignoring case); a field or case with its struct or enum as container.
  private void HandleWorkspaceSymbol(JsonElement id, Envelope envelope)
  {
    var query = "";
    try
    {
      query = envelope.Params?.Deserialize(LspJsonContext.Default.WorkspaceSymbolParams)?.Query ?? "";
    }
    catch (JsonException ex)
    {
      Log(MessageType.Error, $"workspace/symbol: parse error ({ex.Message})");
    }

    var symbols = new List<SymbolInformation>();
    foreach (var (uri, path, text) in WorkspaceDocuments())
    {
      foreach (var item in AnalyzeOnce(text, path).Outline)
      {
        AddSymbols(item, null, uri, query, symbols);
      }
    }

    Send(new Response<SymbolInformation[]?>(id, [.. symbols]), LspJsonContext.Default.ResponseSymbolInformationArray);
  }

  private static void AddSymbols(OutlineItem item, string? container, string uri, string query,
    List<SymbolInformation> symbols)
  {
    if (Matches(item.Name, query))
    {
      symbols.Add(new SymbolInformation(item.Name, LspKind(item.Kind), new Location(uri, ToRange(item.NameSpan)),
        container));
    }

    foreach (var child in item.Children)
    {
      AddSymbols(child, item.Name, uri, query, symbols);
    }
  }

  // The query's letters in the name, in order, ignoring case.
  private static bool Matches(string name, string query)
  {
    var at = 0;
    foreach (var c in query.Where(c => !char.IsWhiteSpace(c)))
    {
      at = name.IndexOf(c.ToString(), at, StringComparison.OrdinalIgnoreCase);
      if (at < 0)
      {
        return false;
      }

      at++;
    }

    return true;
  }

  // Every Fors file under the workspace's folders and the open files'
  // project roots, once each, open ones as the editor has them.
  private IEnumerable<(string Uri, string Path, string Text)> WorkspaceDocuments()
  {
    var roots = _workspaceFolders.Select(folder => (Root: folder, Depth: int.MaxValue))
      .Concat(_textDocuments.Keys.Select(PathOf).OfType<string>().Select(ScanRootOf))
      .Select(r => (Root: Path.GetFullPath(r.Root), r.Depth))
      .DistinctBy(r => r.Root, PathComparer);
    var seen = new HashSet<string>(PathComparer);
    foreach (var file in roots.SelectMany(r => FilesUnder(r.Root, r.Depth)).Select(Path.GetFullPath))
    {
      if (!seen.Add(file))
      {
        continue;
      }

      var open = _textDocuments.FirstOrDefault(d =>
        PathOf(d.Key) is { } openPath && PathComparer.Equals(Path.GetFullPath(openPath), file));
      if (open.Key is not null)
      {
        yield return (open.Key, file, open.Value);
        continue;
      }

      string? text;
      try
      {
        text = File.ReadAllText(file);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        text = null;
      }

      if (text is not null)
      {
        yield return (FileUri(file), file, text);
      }
    }
  }

  private void HandleSemanticTokens(JsonElement id, Envelope envelope)
  {
    var tokens = TryGetDocumentRequest(envelope, "semanticTokens", out var text)
      ? GetSemanticTokens(text)
      : null;
    Send(new Response<SemanticTokens?>(id, tokens), LspJsonContext.Default.ResponseSemanticTokens);
  }

  // The legend: a token's type is its HighlightKind's position here, and
  // its modifiers are HighlightModifiers' bits, in this order. mutable is
  // Fors's own (as in rust-analyzer); the rest are the LSP's standard names,
  // which themes colour.
  private static readonly string[] TokenTypes =
    ["namespace", "struct", "enum", "enumMember", "parameter", "variable", "property", "function", "interface", "type"];

  private static readonly string[] TokenModifiers = ["declaration", "defaultLibrary", "mutable"];

  private static int TokenType(HighlightKind kind) =>
    kind switch
    {
      HighlightKind.Namespace => 0,
      HighlightKind.Struct => 1,
      HighlightKind.Enum => 2,
      HighlightKind.Case => 3,
      HighlightKind.Parameter => 4,
      HighlightKind.Variable => 5,
      HighlightKind.Field => 6,
      HighlightKind.Function => 7,
      HighlightKind.Trait => 8,
      HighlightKind.TypeAlias => 9,
      _ => throw new UnreachableException($"unhandled highlight kind: {kind}"),
    };

  // Each name as five numbers, its place relative to the one before, as the
  // protocol packs them. The library gives them in order, on one line each,
  // without overlaps; columns already count UTF-16 units.
  private SemanticTokens GetSemanticTokens(string text)
  {
    var data = new List<int>();
    var line = 0;
    var character = 0;
    foreach (var highlight in Analyze(text).Highlights)
    {
      var start = highlight.Span.Start;
      var tokenLine = start.Line - 1;
      var tokenCharacter = start.Column - 1;
      data.Add(tokenLine - line);
      data.Add(tokenLine == line ? tokenCharacter - character : tokenCharacter);
      data.Add(highlight.Span.End.Column - start.Column);
      data.Add(TokenType(highlight.Kind));
      data.Add((int)highlight.Modifiers);
      line = tokenLine;
      character = tokenCharacter;
    }

    return new SemanticTokens([.. data]);
  }

  // The quick fixes for the problems in the range: the fixes the compiler
  // attached to its errors and warnings in this document, the first of each
  // problem's the preferred one.
  private void HandleCodeAction(JsonElement id, Envelope envelope)
  {
    CodeAction[]? actions = null;
    if (TryGetParams(envelope, "codeAction", LspJsonContext.Default.CodeActionParams, out var parameters)
        && parameters is { TextDocument.Uri: { } uri, Range: { Start: not null, End: not null } range }
        && _textDocuments.TryGetValue(uri, out var text))
    {
      _requestUri = uri;
      actions = IsProjectFile(uri) ? [] : [.. CodeActions(uri, text, range)];
    }

    Send(new Response<CodeAction[]?>(id, actions), LspJsonContext.Default.ResponseCodeActionArray);
  }

  private IEnumerable<CodeAction> CodeActions(string uri, string text, Lsp.Range range)
  {
    var compiled = CompileOnce(uri, text);
    var program = Pipeline.Parse(text).Program;
    foreach (var diagnostic in compiled.Diagnostics.Concat(compiled.Warnings)
               .Where(d => d.File is null && Overlaps(ToRange(d.Span), range)))
    {
      var mapped = DiagnosticsMapper.Map(diagnostic, uri);
      var actions = ServerFixes(diagnostic, text, program, uri)
        .Concat(diagnostic.FixList.Select(fix => (fix.Title, Edits: FixEdits(fix, uri, text))))
        .ToList();
      for (var i = 0; i < actions.Count; i++)
      {
        yield return new CodeAction(actions[i].Title, "quickfix", [mapped], i == 0, new WorkspaceEdit(actions[i].Edits));
      }
    }
  }

  // Whether two ranges meet, touching included, so a cursor at either end
  // of a squiggle gets its fixes.
  private static bool Overlaps(Lsp.Range a, Lsp.Range b) =>
    Compare(a.Start, b.End) <= 0 && Compare(b.Start, a.End) <= 0;

  private static int Compare(Lsp.Position a, Lsp.Position b) =>
    a.Line != b.Line ? a.Line.CompareTo(b.Line) : a.Character.CompareTo(b.Character);

  // The document formatted, as one edit replacing the whole text, or none
  // when it is formatted already or has errors (which the squiggles show).
  // The editor's tab size and spaces are ignored: Fors has one layout.
  private void HandleFormatting(JsonElement id, Envelope envelope)
  {
    TextEdit[]? edits = null;
    if (TryGetDocumentRequest(envelope, "formatting", out var text))
    {
      var result = Pipeline.Format(text);
      if (!result.Formatted)
      {
        Log(MessageType.Info, $"formatting: not formatted, the document has {result.Diagnostics.Count} error(s)");
      }

      edits = !result.Formatted || result.Text == text ? [] : [new TextEdit(WholeText(text), result.Text)];
    }

    Send(new Response<TextEdit[]?>(id, edits), LspJsonContext.Default.ResponseTextEditArray);
  }

  // From the start to the end of the text, the last line counted in UTF-16
  // units as C# counts a string.
  private static Lsp.Range WholeText(string text)
  {
    var lastBreak = text.LastIndexOf('\n');
    var line = text.Count(c => c == '\n');
    return new Lsp.Range(new Lsp.Position(0, 0), new Lsp.Position(line, text.Length - lastBreak - 1));
  }

  // A request whose params name only a document: false (with a log line)
  // when they are broken or the document isn't open.
  private bool TryGetDocumentRequest(Envelope envelope, string name, [NotNullWhen(true)] out string? text)
  {
    text = null;
    try
    {
      if (envelope.Params?.Deserialize(LspJsonContext.Default.TextDocumentParams) is not
          { TextDocument: { Uri: not null } textDocument })
      {
        Log(MessageType.Warning, $"{name}: missing or incomplete params");
        return false;
      }

      if (!_textDocuments.TryGetValue(textDocument.Uri, out text))
      {
        Log(MessageType.Warning, $"{name}: {textDocument.Uri} not opened");
        return false;
      }

      _requestUri = textDocument.Uri;
      return true;
    }
    catch (JsonException ex)
    {
      Log(MessageType.Error, $"{name}: parse error ({ex.Message})");
      return false;
    }
  }

  private void HandleInlayHint(JsonElement id, Envelope envelope)
  {
    InlayHint[]? hints = null;
    try
    {
      if (envelope.Params?.Deserialize(LspJsonContext.Default.InlayHintParams) is not
          { TextDocument: { Uri: not null } textDocument, Range: { Start: not null, End: not null } range })
      {
        Log(MessageType.Warning, "inlayHint: missing or incomplete params");
      }
      else if (!_textDocuments.TryGetValue(textDocument.Uri, out var text))
      {
        Log(MessageType.Warning, $"inlayHint: {textDocument.Uri} not opened");
      }
      else
      {
        _requestUri = textDocument.Uri;
        hints = GetInlayHints(text, range);
      }
    }
    catch (JsonException ex)
    {
      Log(MessageType.Error, $"inlayHint: parse error ({ex.Message})");
    }

    Send(new Response<InlayHint[]?>(id, hints), LspJsonContext.Default.ResponseInlayHintArray);
  }

  // The type each pipe stage gives, after the stage, the flow tooling idea:
  // only in a pipe written over several lines, at a stage that ends its
  // line, so the hints line up down the chain where the types would
  // otherwise go in comments. A one-line pipe gets none (every
  // `x >> print` would show `none`); hover still gives a name's type.
  // And the type of a name bound without one, after the name, `-> total`
  // and `: int`, where the value doesn't show it itself; not when the stage
  // the value ends with has its own hint, which says the same.
  private InlayHint[] GetInlayHints(string text, Lsp.Range range)
  {
    var analysis = Analyze(text);
    var stages = analysis.Stages
      .Where(s => EndsLine(text, s.End.Index) && IsInMultiLinePipe(text, s.End.Index))
      .DistinctBy(s => s.End.Index)
      .ToList();
    var hinted = stages.Select(s => s.End.Index).ToHashSet();
    bool InRange(Position at) => at.Line - 1 >= range.Start.Line && at.Line - 1 <= range.End.Line;
    return
    [
      .. stages
        .Where(s => InRange(s.End))
        .Select(s => new InlayHint(
          new Lsp.Position(s.End.Line - 1, s.End.Column - 1),
          s.Type,
          InlayHintKind.Type,
          PaddingLeft: true)),
      .. analysis.BindHints
        .Where(b => InRange(b.End) && !hinted.Contains(b.ValueEnd.Index))
        .Select(b => new InlayHint(
          new Lsp.Position(b.End.Line - 1, b.End.Column - 1),
          $": {b.Type}",
          InlayHintKind.Type,
          PaddingLeft: false)),
    ];
  }

  private static bool EndsLine(string text, int index)
  {
    for (var i = index; i < text.Length; i++)
    {
      switch (text[i])
      {
        case ' ' or '\t':
          continue;
        case '\n' or '\r' or '#':
          return true;
        default:
          return false;
      }
    }

    return true;
  }

  // Whether the line ending at index starts with `>>` (a stage on a line of
  // its own), or the flow goes on on a later line (`>>`, `->` or `=>`
  // first, past blank and comment lines, as the Terminator pass does), so
  // the first stage of a chain gets its hint too.
  private static bool IsInMultiLinePipe(string text, int index)
  {
    var lineStart = text.LastIndexOf('\n', Math.Max(0, index - 1)) + 1;
    if (text.AsSpan(lineStart, index - lineStart).TrimStart().StartsWith(">>"))
    {
      return true;
    }

    var next = text.IndexOf('\n', index);
    while (next >= 0)
    {
      var end = text.IndexOf('\n', next + 1);
      var line = text.AsSpan(next + 1, (end < 0 ? text.Length : end) - next - 1).Trim();
      if (line.IsEmpty || line.StartsWith("#"))
      {
        next = end;
        continue;
      }

      return line.StartsWith(">>") || line.StartsWith("->") || line.StartsWith("=>");
    }

    return false;
  }

  private bool TryGetPositionRequest(Envelope envelope, string name, [NotNullWhen(true)] out string? uri,
    [NotNullWhen(true)] out string? text, [NotNullWhen(true)] out Lsp.Position? position)
  {
    uri = null;
    text = null;
    position = null;
    try
    {
      if (envelope.Params?.Deserialize(LspJsonContext.Default.TextDocumentPositionParams) is not
          { TextDocument: { Uri: not null } textDocument, Position: { } found })
      {
        Log(MessageType.Warning, $"{name}: missing or incomplete params");
        return false;
      }

      if (!_textDocuments.TryGetValue(textDocument.Uri, out text))
      {
        Log(MessageType.Warning, $"{name}: {textDocument.Uri} not opened");
        return false;
      }

      uri = textDocument.Uri;
      _requestUri = uri;
      position = found;
      return true;
    }
    catch (JsonException ex)
    {
      Log(MessageType.Error, $"{name}: parse error ({ex.Message})");
      return false;
    }
  }

  private void Exit()
  {
    _exitCode = _shutdown ? 0 : 1;
  }

  private static string TextBeforeCursor(string text, Lsp.Position position)
  {
    var line = LineAt(text, position.Line);
    return line[..Math.Clamp(position.Character, 0, line.Length)];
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

  // A function declaration whose body stops the program with a todo named
  // after it, so it runs before it is written. The name is mirrored into the
  // message; the last stop selects the todo line, to type over it or keep it.
  private static readonly CompletionItem FunctionSnippet = new(
    "fn …",
    CompletionItemKind.Snippet,
    Detail: "a function with a todo body",
    FilterText: "fn",
    InsertText: "fn ${1:name}($2): ${3:int} {\n  ${4:\"${1:name}\" >> todo}\n}$0",
    InsertTextFormat: InsertTextFormat.Snippet);

  private CompletionItem[] GetCompletions(string before, ProgramNode program, string text, int offset)
  {
    // `use std.strings.{`: the module's names; `use std.time.{`: the
    // modules in the namespace; `use std.time.dates.{`: the names of a
    // standard module written in Fors.
    if (TryGetUseListModule(before, out var module))
    {
      var inside = $"{module}.";
      var written = NamesInUseList(before, text, offset);
      CompletionItem[] offered =
      [
        .. module.StartsWith($"{Pipeline.PackageRoot}.", StringComparison.Ordinal)
          ? PackageMembers(module)
          : [],
        .. Pipeline.Builtins.Where(b => b.Module == module)
          .Select(BuiltinItem),
        .. Pipeline.Modules.Select(m => m.Path)
          .Where(m => m.StartsWith(inside, StringComparison.Ordinal) && !Pipeline.IsStandardLibraryOnly(m))
          .Select(m => m[inside.Length..].Split('.')[0])
          .Distinct()
          .Select(m => new CompletionItem(m, CompletionItemKind.Module)),
        // a case comes in with its enum, never by itself
        .. Analyze(text).ModuleMembers.Where(m => (m.Prefix == module || m.Module == module) && m.Kind != SymbolKind.Case)
          .Select(MemberItem).DistinctBy(i => i.Label),
      ];
      return [.. offered.Where(i => !written.Contains(i.Label)).DistinctBy(i => i.Label)];
    }

    if (UseLineItems(before) is { } useItems)
    {
      return useItems;
    }

    if (FieldItems(text, offset, before) is { } fieldItems)
    {
      return fieldItems;
    }

    if (MatchItems(text, offset, before) is { } matchItems)
    {
      return matchItems;
    }

    var path = PathBeforeCursor(before);
    var dot = path.LastIndexOf('.');
    if (dot < 0)
    {
      // After a pipe only a call target can follow, so the other keywords
      // would never be valid there.
      var afterPipe = before[..^path.Length].TrimEnd().EndsWith(">>", StringComparison.Ordinal);
      IEnumerable<string> keywords = afterPipe ? ["for", "then", "match"] : Pipeline.Keywords;

      var analysis = Analyze(text);

      // Where a type or a trait belongs, only those.
      var wordStart = offset - path.Length;
      var place = PlaceAfter([
        .. Pipeline.Parse(text).Tokens.Where(t => t.Kind != Lexing.TokenKind.EOF && t.Span.End.Index <= wordStart)
      ]);
      // where a type or trait goes: the file's own, then those of modules
      // the file doesn't use yet, with the use
      if (place is Place.Type or Place.Trait)
      {
        CompletionItem[] own = place == Place.Type
          ? [.. TypeItems(program, analysis, offset).DistinctBy(i => i.Label)]
          : [.. TraitItems(program, analysis).DistinctBy(i => i.Label)];
        return
        [
          .. own,
          .. ImportItems(program, text, CatalogOnce(text, offset))
            .Where(i => i.Kind == CompletionItemKind.Module || Fits(place, i.Kind))
            .Where(i => own.All(t => t.Label != i.Label))
            .DistinctBy(i => (i.Label, i.LabelDetails?.Description)),
        ];
      }

      CompletionItem[] all =
      [
        .. LocalNames(analysis, offset),
        .. FileNames(program, analysis),
        .. analysis.TraitFunctions.Select(f => new CompletionItem(f.Name, CompletionItemKind.Function, f.Detail,
          f.Documentation == "" ? null : new MarkupContent(f.Documentation))),
        .. analysis.Enums.Select(e => new CompletionItem(e.Name, CompletionItemKind.Enum, e.Detail,
          e.Documentation == "" ? null : new MarkupContent(e.Documentation))),
        .. analysis.Cases.Select(c => new CompletionItem(c.Name, CompletionItemKind.EnumMember, c.Detail,
          c.Documentation == "" ? null : new MarkupContent(c.Documentation))),
        new("std", CompletionItemKind.Module),
        .. PackageNames().Take(1).Select(_ => new CompletionItem(Pipeline.PackageRoot, CompletionItemKind.Module)),
        .. Pipeline.Builtins.Where(b => b.Module == null)
          .Select(BuiltinItem),
        .. keywords.Select(k => new CompletionItem(k, CompletionItemKind.Keyword)),
      ];

      CompletionItem[] bare = [.. all.Where(i => i.Label.Length > 0).DistinctBy(i => i.Label)];
      var catalog = CatalogOnce(text, offset);

      // After a pipe whose value is known: what takes it first.
      if (afterPipe && catalog.PipedType is not null)
      {
        return [.. PipeItems(catalog, bare, program, text)];
      }

      // A function can only be declared at the top level, so the snippet is
      // only offered for a word at the very start of a line.
      var atLineStart = before.Length == path.Length;
      return
      [
        .. bare,
        .. ImportItems(program, text, catalog).Where(i => bare.All(b => b.Label != i.Label))
          .DistinctBy(i => (i.Label, i.LabelDetails?.Description)),
        .. atLineStart ? [FunctionSnippet] : Array.Empty<CompletionItem>()
      ];
    }

    // `p.` or `p.pos.`, where p is a struct: its fields; `pair.` or `p.1.`,
    // where it is a tuple: its items by their places.
    var analyzed = Analyze(text);
    var pathType = PathType(path[..dot], analyzed, offset);
    if (TupleItems(pathType) is { } items)
    {
      return [.. items.Select((t, i) => new CompletionItem($"{i}", CompletionItemKind.Field, $"{i}: {t}"))];
    }

    if (analyzed.Structs.FirstOrDefault(st => st.Name == StructName(pathType))?.Fields is { } fields)
    {
      return [.. fields.Select(f => new CompletionItem(f.Name, CompletionItemKind.Field, f.Detail))];
    }

    // `common.`: the pub names of a module of the program's own; where a
    // type or trait goes, only those.
    var pathPlace = PlaceAfter([
      .. Pipeline.Parse(text).Tokens.Where(t => t.Kind != Lexing.TokenKind.EOF && t.Span.End.Index <= offset - path.Length)
    ]);
    var members = analyzed.ModuleMembers.Where(m => m.Prefix == path[..dot])
      .Where(m => pathPlace switch
      {
        Place.Trait => m.Kind == SymbolKind.Trait,
        Place.Type => m.Kind is SymbolKind.Struct or SymbolKind.Enum or SymbolKind.TypeAlias,
        _ => m.Kind != SymbolKind.Trait,
      })
      .ToList();
    if (members.Count > 0)
    {
      return
      [
        .. members.Select(MemberItem)
      ];
    }

    // `lists.` without `use std.lists`: its names, adding the use
    if (UnusedModuleMembers(path[..dot], program, text, CatalogOnce(text, offset))
          ?.Where(i => pathPlace is not (Place.Type or Place.Trait) || Fits(pathPlace, i.Kind)).ToArray()
        is { Length: > 0 } unused)
    {
      return unused;
    }

    var prefix = Resolve(path[..dot], UsedNames(program.Uses));
    var modulePrefix = $"{prefix}.";
    if (prefix == Pipeline.PackageRoot)
    {
      return [.. PackageNames().Select(n => new CompletionItem(n, CompletionItemKind.Module))];
    }

    if (prefix.StartsWith($"{Pipeline.PackageRoot}.", StringComparison.Ordinal))
    {
      return PackageMembers(prefix);
    }

    return
    [
      .. Pipeline.Builtins.Where(b => b.Module == prefix)
        .Select(BuiltinItem),
      // Every module and namespace, also those written only in Fors
      // (std.env, std.time.dates), which have no built-ins.
      .. Pipeline.Modules.Select(m => m.Path)
        .Where(m => m.StartsWith(modulePrefix, StringComparison.Ordinal))
        .Where(m => !Pipeline.IsStandardLibraryOnly(m) || (_requestUri is { } uri && SourceKindOf(uri) == SourceKind.StandardLibrary))
        .Select(m => m[modulePrefix.Length..].Split('.')[0])
        .Distinct()
        .Select(m => new CompletionItem(m, CompletionItemKind.Module))
    ];
  }

  private Hover? GetHover(string text, Lsp.Position position)
  {
    // The program's own names first: the type checker resolved them with
    // their scopes, so a local named like a built-in shows the local.
    var analysis = Analyze(text);
    if (analysis.Symbols.LastOrDefault(s => Contains(s.Span, position)) is { } symbol)
    {
      var local = analysis.Locals.Any(l => l.Definition == symbol.Definition);
      return new Hover(new MarkupContent(SymbolMarkdown(symbol, local)), ToRange(symbol.Span));
    }

    // A call to a native shows the shape it used, with the types the
    // arguments gave its type parameters.
    if (analysis.NativeCalls.LastOrDefault(c => Contains(c.Span, position)) is { } call)
    {
      // The same layout as a built-in's declarations.
      var callMarkdown = $"```fors\n{call.Detail}\n```\n{call.Documentation}\n";
      return new Hover(new MarkupContent(callMarkdown), ToRange(call.Span));
    }

    var program = Pipeline.Parse(text).Program;
    if (FindPathAt(text, position, program) is not { } found
        || HoverMarkdown(found.Path, analysis.FileModules) is not { } markdown)
    {
      return null;
    }

    return new Hover(new MarkupContent(markdown), found.Range);
  }

  private static string SymbolMarkdown(SymbolInfo symbol, bool local)
  {
    var code = $"```fors\n{KindLabel(symbol.Kind, local)}{symbol.Detail}\n```";
    return symbol.Documentation == "" ? code : $"{code}\n\n{symbol.Documentation}";
  }

  // What kind of name a hover is about, as TypeScript shows it, for names
  // whose line doesn't say so itself (a function's starts with `fn`): a
  // variable is local inside a function, `for` or `then`, global at the top.
  private static string KindLabel(SymbolKind kind, bool local) =>
    kind switch
    {
      SymbolKind.Parameter => "(parameter) ",
      SymbolKind.Field => "(field) ",
      SymbolKind.Case => "(case) ",
      SymbolKind.Variable => local ? "(local) " : "(global) ",
      // a function declared inside another, which only its block sees
      SymbolKind.Function when local => "(local) ",
      _ => "",
    };

  private Location[]? GetDefinition(string uri, string text, Lsp.Position position)
  {
    // The program's own names first, as in hover: the type checker knows
    // where each one was declared, in this same document. The URI goes back
    // as the client sent it, so the editor matches it to the open tab.
    // A name from a module goes to that module's file.
    var analysis = Analyze(text);
    if (analysis.Symbols.LastOrDefault(s => Contains(s.Span, position)) is { } symbol)
    {
      var target = symbol.Definition.Start.File is { } definitionFile ? FileUri(definitionFile) : uri;
      return [new Location(target, ToRange(symbol.Definition))];
    }

    var program = Pipeline.Parse(text).Program;
    if (FindPathAt(text, position, program) is not { } found)
    {
      return null;
    }

    if (FindBuiltin(found.Path) is { Declarations.Count: > 0 } builtin)
    {
      return [.. builtin.Declarations.Select(d => new Location(FileUri(d.File), ToRange(d.Span)))];
    }

    if (Pipeline.Modules.Concat(analysis.FileModules).FirstOrDefault(m => m.Path == found.Path) is
        { File: { } file })
    {
      var start = new Lsp.Position(0, 0);
      return [new Location(FileUri(file), new Lsp.Range(start, start))];
    }

    return null;
  }

  private SignatureHelp? GetSignatureHelp(string text, Lsp.Position position)
  {
    if (FindOpenCall(text, OffsetAt(text, position)) is not { } call)
    {
      return null;
    }

    var before = text[..call.Open];
    var callee = PathBeforeCursor(before);
    var rest = before[..^callee.Length].TrimEnd();
    if (callee.Length == 0 || callee.EndsWith('.') || IsFnKeywordAtEnd(rest))
    {
      return null;
    }

    // In `text >> split(`, the pipe already fills the first parameter.
    var piped = rest.EndsWith(">>", StringComparison.Ordinal);
    var active = call.Commas + (piped ? 1 : 0);

    // The type checker's view of the call, when it resolved the name to a
    // native or one of the program's own functions: each shape with the types
    // the arguments so far give it, opened at the shape the first argument
    // picks. The callee's name ends right
    // before the `(`.
    if (Analyze(text).CallSites.LastOrDefault(s => s.Span.End.Index == call.Open) is { } site)
    {
      return new SignatureHelp([.. site.Signatures.Select(SignatureFor)], site.ActiveSignature, active);
    }

    var program = Pipeline.Parse(text).Program;
    if (FindBuiltin(Resolve(callee, UsedNames(program.Uses))) is not { Declarations.Count: > 0 } builtin)
    {
      return null;
    }

    return new SignatureHelp([.. builtin.Declarations.Select(SignatureFor)], 0, active);
  }

  private static SignatureInformation SignatureFor(CallSignature signature)
  {
    var documentation = signature.Documentation.Length > 0 ? new MarkupContent(signature.Documentation) : null;
    return new SignatureInformation(
      signature.Label,
      documentation,
      [.. signature.Parameters.Select(p => new ParameterInformation([p.Start, p.End]))]);
  }

  private static SignatureInformation SignatureFor(BuiltinDeclaration declaration)
  {
    const string prefix = "native ";
    var native = Pipeline.Parse(prefix + declaration.Signature).Program.NativeFunctions.FirstOrDefault();
    ParameterInformation[] parameters =
    [
      .. native?.Parameters.Select(p =>
        new ParameterInformation([p.Span.Start.Index - prefix.Length, p.Span.End.Index - prefix.Length])) ?? [],
    ];

    var documentation = declaration.Documentation.Length > 0 ? new MarkupContent(declaration.Documentation) : null;
    return new SignatureInformation(declaration.Signature, documentation, parameters);
  }

  // The innermost `(` still open at `end`, and how many commas sit directly
  // inside it. Lists in between are skipped, so `f([1, 2` is still inside
  // `f`, but a block isn't: its code is no argument list.
  private static (int Open, int Commas)? FindOpenCall(string text, int end)
  {
    var open = new List<(char Bracket, int Index, int Commas)>();
    for (var i = 0; i < end; i++)
    {
      switch (text[i])
      {
        // An interpolation (`"{`) is code again until its `}`, so a call
        // inside one gets help; it stops the search like a block does.
        // A raw string, `r"…"`, or raw text, `r"""` to its closing line:
        // no escapes or interpolations in either.
        case '"' when i > 0 && text[i - 1] == 'r' && (i < 2 || !IsIdentifierChar(text[i - 2])):
          if (i + 2 < text.Length && text[i + 1] == '"' && text[i + 2] == '"')
          {
            var lineEnd = text.IndexOf('\n', i);
            i = lineEnd < 0 ? end : lineEnd;
            while (i < end)
            {
              var next = text.IndexOf('\n', i + 1);
              var line = text[(i + 1)..(next < 0 ? text.Length : next)];
              if (line.TrimStart().StartsWith("\"\"\"", StringComparison.Ordinal))
              {
                i = i + 1 + line.IndexOf("\"\"\"", StringComparison.Ordinal) + 2;
                break;
              }

              i = next < 0 ? end : next;
            }
          }
          else
          {
            i++;
            while (i < end && text[i] != '"' && text[i] != '\n')
            {
              i++;
            }
          }

          break;
        case '"':
          i++;
          if (SkipStringText(text, ref i, end))
          {
            open.Add(('I', i, 0));
          }

          break;
        case '}' when open.Count > 0 && open[^1].Bracket == 'I':
          open.RemoveAt(open.Count - 1);
          i++;
          if (SkipStringText(text, ref i, end))
          {
            open.Add(('I', i, 0));
          }

          break;
        case '#':
          while (i < end && text[i] != '\n')
          {
            i++;
          }

          break;
        case '(' or '[' or '{':
          open.Add((text[i], i, 0));
          break;
        case ')' or ']' or '}':
          if (open.Count > 0)
          {
            open.RemoveAt(open.Count - 1);
          }

          break;
        case ',':
          if (open.Count > 0)
          {
            open[^1] = open[^1] with { Commas = open[^1].Commas + 1 };
          }

          break;
      }
    }

    for (var i = open.Count - 1; i >= 0; i--)
    {
      switch (open[i].Bracket)
      {
        case '(':
          return (open[i].Index, open[i].Commas);
        case '{' or 'I':
          return null;
      }
    }

    return null;
  }

  // Moves past a string's text, from just after its opening quote or the
  // `}` of an interpolation, to its closing quote, the end of its line or
  // the `{` of an interpolation (true), with escapes skipped.
  private static bool SkipStringText(string text, ref int i, int end)
  {
    for (; i < end && text[i] != '"' && text[i] != '\n'; i++)
    {
      if (text[i] == '{')
      {
        return true;
      }

      if (text[i] == '\\' && i + 1 < end && text[i + 1] != '\n')
      {
        i++;
      }
    }

    return false;
  }

  private static bool IsFnKeywordAtEnd(string text) =>
    text.EndsWith("fn", StringComparison.Ordinal) && (text.Length == 2 || !IsIdentifierChar(text[^3]));

  private static int OffsetAt(string text, Lsp.Position position)
  {
    var start = 0;
    for (var i = 0; i < position.Line; i++)
    {
      var lineBreak = text.IndexOf('\n', start);
      if (lineBreak < 0)
      {
        return text.Length;
      }

      start = lineBreak + 1;
    }

    return start + Math.Clamp(position.Character, 0, LineAt(text, position.Line).Length);
  }

  // A renamed item's original name (`split` in `{split -> cut}`) is found
  // by its span, since the text alone would read it as a bare `split`.
  private static (string Path, Lsp.Range Range)? FindPathAt(string text, Lsp.Position position, ProgramNode program)
  {
    foreach (var use in program.Uses.Where(u => u.Items is not null))
    {
      var module = string.Join('.', use.Path.Select(p => p.Text));
      foreach (var item in use.Items!)
      {
        if (Contains(item.Name.Span, position))
        {
          return ($"{module}.{item.Name.Text}", ToRange(item.Name.Span));
        }
      }
    }

    if (PathAtCursor(LineAt(text, position.Line), position.Character) is not { } found)
    {
      return null;
    }

    var range = new Lsp.Range(
      position with { Character = found.Start },
      position with { Character = found.End });
    return (Resolve(found.Path, UsedNames(program.Uses)), range);
  }

  private static bool Contains(Span span, Lsp.Position position) =>
    span.Start.Line == position.Line + 1 &&
    span.End.Line == position.Line + 1 &&
    span.Start.Column - 1 <= position.Character &&
    position.Character < span.End.Column - 1;

  private static Lsp.Range ToRange(Span span) =>
    new(
      new Lsp.Position(span.Start.Line - 1, span.Start.Column - 1),
      new Lsp.Position(span.End.Line - 1, span.End.Column - 1));

  private static string FileUri(string path) => Lsp.DiagnosticsMapper.FileUri(path);

  private static BuiltinInfo? FindBuiltin(string path)
  {
    var dot = path.LastIndexOf('.');
    var module = dot < 0 ? null : path[..dot];
    var name = path[(dot + 1)..];
    return Pipeline.Builtins.FirstOrDefault(b => b.Module == module && b.Name == name);
  }

  // fileModules are the program's own, which the file loaded.
  // A module's summary in a list: the first sentence of its header, its
  // lines joined, since a header is wrapped to fit the editor.
  private static string FirstSentence(string documentation)
  {
    var paragraph = string.Join(' ', documentation.Split("\n\n")[0].Split('\n').Select(l => l.Trim()));
    var end = paragraph.IndexOf(". ", StringComparison.Ordinal);
    return end < 0 ? paragraph : paragraph[..(end + 1)];
  }

  private static string? HoverMarkdown(string path, IReadOnlyList<ModuleInfo> fileModules)
  {
    if (FindBuiltin(path) is { } builtin)
    {
      return DeclarationsMarkdown(builtin);
    }

    var modules = Pipeline.Modules.Concat(fileModules).ToList();
    var info = modules.FirstOrDefault(m => m.Path == path);
    return info is null ? null : ModuleAndNamespaceMarkdown(info, modules);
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

  private static string ModuleAndNamespaceMarkdown(ModuleInfo info, IReadOnlyList<ModuleInfo> modules)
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
      foreach (var module in modules)
      {
        if (!module.Path.StartsWith(prefix, StringComparison.Ordinal) ||
            module.Path.IndexOf('.', prefix.Length) >= 0 || Pipeline.IsStandardLibraryOnly(module.Path))
        {
          continue;
        }

        var docs = module.Documentation != string.Empty ? $": {FirstSentence(module.Documentation)}\n" : "\n";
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

  // The locals visible at the cursor (parameters, and names bound in the
  // blocks, loops and thens around it), innermost first, so that one which
  // shadows another, or a top-level name, is the one kept.
  private static IEnumerable<CompletionItem> LocalNames(AnalysisResult analysis, int offset)
  {
    return analysis.Locals
      .Where(l => l.Visible.Start.Index <= offset && offset < l.Visible.End.Index)
      .OrderByDescending(l => l.Definition.Start.Index)
      .Select(l => new CompletionItem(l.Name,
        l.Kind == SymbolKind.Function ? CompletionItemKind.Function : CompletionItemKind.Variable, l.Detail));
  }

  // The fields of what a path such as `p` or `p.pos` is, when that is a
  // struct: p's type from its declaration visible at the cursor (the
  // innermost local, otherwise the last top-level one), then field by field.
  // The type of a path's value as text: a local visible at the cursor or the
  // last top-level declaration before it, then field by field through
  // structs and item by item (`pair.1`) through tuples.
  private static string? PathType(string path, AnalysisResult analysis, int offset)
  {
    var segments = path.Split('.');
    var local = analysis.Locals
      .Where(l => l.Name == segments[0] && l.Visible.Start.Index <= offset && offset < l.Visible.End.Index)
      .MaxBy(l => l.Definition.Start.Index);
    // otherwise a top-level variable: not a field, a parameter or a local
    // somewhere else that only shares the name
    var locals = analysis.Locals.Select(l => l.Definition).ToHashSet();
    var type = local?.Type ?? analysis.Symbols
      .Where(s => s.Name == segments[0] && s.Kind == SymbolKind.Variable && s.Span == s.Definition
                  && !locals.Contains(s.Definition) && s.Definition.Start.Index < offset)
      .MaxBy(s => s.Definition.Start.Index)?.Type;

    foreach (var segment in segments.Skip(1))
    {
      type = int.TryParse(segment, out var index)
        ? TupleItems(type) is { } items && index < items.Count ? items[index] : null
        : analysis.Structs.FirstOrDefault(s => s.Name == StructName(type))?.Fields
          .FirstOrDefault(f => f.Name == segment)?.Type;
    }

    return type;
  }

  // A tuple type's item types, read from its text: `(int, [string])` gives
  // `int` and `[string]`; null for any other type, an optional tuple too.
  private static List<string>? TupleItems(string? type)
  {
    if (type is not ['(', .., ')'])
    {
      return null;
    }

    var items = new List<string>();
    var depth = 0;
    var start = 1;
    for (var i = 1; i < type.Length - 1; i++)
    {
      switch (type[i])
      {
        case '(' or '[':
          depth++;
          break;
        case ')' or ']':
          depth--;
          break;
        case ',' when depth == 0:
          items.Add(type[start..i].Trim());
          start = i + 1;
          break;
      }
    }

    items.Add(type[start..^1].Trim());
    return items.Count >= 2 ? items : null;
  }

  // The struct's name in a type's text: `LogLine` in `LogLine[int]?`.
  private static string? StructName(string? type)
  {
    var name = type?.TrimEnd('?');
    var bracket = name?.IndexOf('[') ?? -1;
    return bracket > 0 ? name![..bracket] : name;
  }

  private static IEnumerable<CompletionItem> FileNames(ProgramNode program, AnalysisResult analysis)
  {
    // The type checker's view of each declaration, by where its name is:
    // what hover shows, as the item's detail and documentation.
    var declarations = analysis.Symbols
      .Where(s => s.Span == s.Definition)
      .GroupBy(s => s.Span.Start.Index)
      .ToDictionary(g => g.Key, g => g.First());

    CompletionItem Item(string name, Span nameSpan, CompletionItemKind kind)
    {
      if (!declarations.TryGetValue(nameSpan.Start.Index, out var symbol))
      {
        return new CompletionItem(name, kind);
      }

      var documentation = symbol.Documentation == "" ? null : new MarkupContent(symbol.Documentation);
      return new CompletionItem(name, kind, symbol.Detail, documentation);
    }

    foreach (var (name, path) in UsedNames(program.Uses))
    {
      if (Pipeline.Modules.Any(m => m.Path == path))
      {
        yield return new CompletionItem(name, CompletionItemKind.Module);
      }
      else if (FindBuiltin(path) is { } builtin)
      {
        yield return BuiltinItem(builtin) with { Label = name };
      }
      else
      {
        yield return new CompletionItem(name, CompletionItemKind.Function);
      }
    }

    foreach (var function in program.Functions)
    {
      yield return Item(function.Name, function.NameSpan, CompletionItemKind.Function);
    }

    foreach (var structDeclaration in program.Structs)
    {
      yield return Item(structDeclaration.Name, structDeclaration.NameSpan, CompletionItemKind.Struct);
    }

    // The last binding of a name first, so it is the one kept: it is what
    // the rest of the file sees.
    foreach (var statement in program.Statements.OfType<BindStatement>().Reverse())
    {
      yield return Item(statement.Name, statement.NameSpan, CompletionItemKind.Variable);
    }
  }

  // A name a module gives, as a completion item.
  private static CompletionItem MemberItem(ModuleMemberInfo m) =>
    new(m.Name, m.Kind switch
      {
        SymbolKind.Function => CompletionItemKind.Function,
        SymbolKind.Struct => CompletionItemKind.Struct,
        SymbolKind.Enum => CompletionItemKind.Enum,
        SymbolKind.Case => CompletionItemKind.EnumMember,
        SymbolKind.Trait => CompletionItemKind.Interface,
        SymbolKind.TypeAlias => CompletionItemKind.TypeParameter,
        _ => CompletionItemKind.Variable,
      }, m.Detail.StartsWith("pub ", StringComparison.Ordinal) ? m.Detail[4..] : m.Detail,
      m.Documentation == "" ? null : new MarkupContent(m.Documentation));

  // The names a `use … .{` list on this line already holds, before and
  // after the cursor, leaving out the one being typed, so completion doesn't
  // offer them again.
  private static HashSet<string> NamesInUseList(string before, string text, int offset)
  {
    var open = before.IndexOf(".{", StringComparison.Ordinal);
    var lineEnd = text.IndexOf('\n', Math.Min(offset, text.Length));
    var after = text[Math.Min(offset, text.Length)..(lineEnd < 0 ? text.Length : lineEnd)];
    var close = after.IndexOf('}');
    var earlier = before[(open + 2)..].Split(',')[..^1];
    var later = (close < 0 ? after : after[..close]).Split(',')[1..];
    return
    [
      .. earlier.Concat(later)
        .Select(item => item.Split("->")[0].Trim())
        .Where(name => name != ""),
    ];
  }

  private static bool TryGetUseListModule(string before, [NotNullWhen(true)] out string? module)
  {
    module = null;
    var line = before.TrimStart();
    if (line.StartsWith("pub ", StringComparison.Ordinal))
    {
      line = line["pub ".Length..].TrimStart();
    }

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

  // Every name the file's uses bring in, with the full path it stands for:
  // `strings` for `use std.strings`, `cut` for `use std.strings.split -> cut`.
  private static Dictionary<string, string> UsedNames(IReadOnlyList<UseDeclaration> uses)
  {
    var names = new Dictionary<string, string>();
    foreach (var use in uses)
    {
      var path = string.Join('.', use.Path.Select(p => p.Text));
      if (use.Items is null)
      {
        Add((use.Alias ?? use.Path[^1]).Text, path);
        continue;
      }

      foreach (var item in use.Items)
      {
        Add((item.Alias ?? item.Name).Text, $"{path}.{item.Name.Text}");
      }
    }

    return names;

    // A name used twice is a compile error, but the file still gets here.
    void Add(string name, string path)
    {
      if (name.Length > 0)
      {
        names.TryAdd(name, path);
      }
    }
  }

  private static string Resolve(string path, Dictionary<string, string> usedNames)
  {
    var dot = path.IndexOf('.');
    var first = dot < 0 ? path : path[..dot];
    return usedNames.TryGetValue(first, out var full) ? full + path[first.Length..] : path;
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
