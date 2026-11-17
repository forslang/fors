using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Fors.LanguageServer.Lsp;
using Fors.LanguageServer.Protocol;

namespace Fors.LanguageServer;

// Find all references and rename: every place a name is written that the
// type checker ties to the same declaration, in the document and in every
// other Fors file of its project (a module's pub function is used from
// other files), read from the editor when open, else from disk.
internal partial class LanguageServer
{
  private static readonly StringComparer PathComparer =
    OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

  private static readonly HashSet<string> SkippedFolders = ["bin", "obj", "build", "node_modules"];

  // A place a name is written: the document, the name's own span (just the
  // name, never `common.` before it) and the name as written there, which
  // differs from the declaration's at a `-> rename`.
  private sealed record Occurrence(string Uri, Span Span, string Written, bool IsDeclaration);

  // Where a name is declared: its file (the document's URI when it has no
  // path) and position, the same from every file that uses it.
  private readonly record struct Declaration(string File, int Index);

  private sealed record Target(Declaration Declaration, SymbolInfo Symbol, Span Span, string Written);

  private void HandleReferences(JsonElement id, Envelope envelope)
  {
    Location[]? locations = null;
    if (TryGetParams(envelope, "references", LspJsonContext.Default.ReferenceParams, out var parameters)
        && parameters is { TextDocument.Uri: { } uri, Position: { } position }
        && _textDocuments.TryGetValue(uri, out var text))
    {
      _requestUri = uri;
      if (FindTarget(uri, text, position) is { } target)
      {
        var includeDeclaration = parameters.Context?.IncludeDeclaration ?? true;
        locations =
        [
          .. Occurrences(uri, text, target.Declaration)
            .Where(o => includeDeclaration || !o.IsDeclaration)
            .Select(o => new Location(o.Uri, ToRange(o.Span)))
        ];
      }
    }

    Send(new Response<Location[]?>(id, locations), LspJsonContext.Default.ResponseLocationArray);
  }

  private void HandlePrepareRename(JsonElement id, Envelope envelope)
  {
    if (!TryGetPositionRequest(envelope, "prepareRename", out var uri, out var text, out var position))
    {
      Send(new Response<PrepareRenameResult?>(id, null), LspJsonContext.Default.ResponsePrepareRenameResult);
      return;
    }

    if (RenameTarget(uri, text, position, out var error) is not { } target)
    {
      SendError(id, JsonRpcConstants.ErrorCodes.RequestFailed, error);
      return;
    }

    Send(new Response<PrepareRenameResult?>(id, new PrepareRenameResult(ToRange(target.Span), target.Written)),
      LspJsonContext.Default.ResponsePrepareRenameResult);
  }

  // Every place written like the name renamed: at a `-> rename` the other
  // name stays, so renaming `double` leaves `use common.double -> d` and the
  // uses of `d` alone, and renaming `d` changes only those.
  private void HandleRename(JsonElement id, Envelope envelope)
  {
    if (!TryGetParams(envelope, "rename", LspJsonContext.Default.RenameParams, out var parameters)
        || parameters is not { TextDocument.Uri: { } uri, Position: { } position, NewName: { } newName }
        || !_textDocuments.TryGetValue(uri, out var text))
    {
      Send(new Response<WorkspaceEdit?>(id, null), LspJsonContext.Default.ResponseWorkspaceEdit);
      return;
    }

    _requestUri = uri;
    if (RenameTarget(uri, text, position, out var error) is not { } target)
    {
      SendError(id, JsonRpcConstants.ErrorCodes.RequestFailed, error);
      return;
    }

    if (NameError(newName, target.Symbol.Kind) is { } nameError)
    {
      SendError(id, JsonRpcConstants.ErrorCodes.RequestFailed, nameError);
      return;
    }

    var changes = Occurrences(uri, text, target.Declaration)
      .Where(o => o.Written == target.Written)
      .GroupBy(o => o.Uri)
      .ToDictionary(g => g.Key, g => g.Select(o => new TextEdit(ToRange(o.Span), newName)).ToArray());
    Send(new Response<WorkspaceEdit?>(id, new WorkspaceEdit(changes)), LspJsonContext.Default.ResponseWorkspaceEdit);
  }

  // The name at the cursor when it can be renamed: one of the program's own,
  // not the standard library's (Ok, a field of Project), whose files aren't
  // the program's to change.
  private Target? RenameTarget(string uri, string text, Lsp.Position position, out string error)
  {
    error = "";
    if (FindTarget(uri, text, position) is not { } target)
    {
      error = "there is no name of the program's own here to rename";
      return null;
    }

    if (target.Symbol.Definition.Start.File is { } file && Pipeline.IsStandardLibraryFile(file))
    {
      error = $"'{target.Written}' belongs to the standard library and can't be renamed";
      return null;
    }

    return target;
  }

  // Why a new name can't be used, or null: it must be an identifier and no
  // keyword, and a struct, enum or case starts with a capital letter (which
  // patterns rely on), any other name with a small one or `_`.
  private static string? NameError(string name, SymbolKind kind)
  {
    if (name.Length == 0 || !char.IsAsciiLetter(name[0]) && name[0] != '_'
                         || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
    {
      return $"'{name}' isn't a name: use letters, digits and '_', not starting with a digit";
    }

    if (Pipeline.Keywords.Contains(name))
    {
      return $"'{name}' is a keyword";
    }

    var capital = char.IsAsciiLetterUpper(name[0]);
    return kind switch
    {
      SymbolKind.Struct or SymbolKind.Enum or SymbolKind.Case or SymbolKind.Trait or SymbolKind.TypeAlias
        when !capital =>
        $"'{name}' must start with a capital letter, as a {KindName(kind)}'s name does",
      SymbolKind.Variable or SymbolKind.Parameter or SymbolKind.Function or SymbolKind.Field when capital =>
        $"'{name}' must start with a small letter or '_', as a {KindName(kind)}'s name does",
      _ => null,
    };
  }

  private static string KindName(SymbolKind kind) =>
    kind switch
    {
      SymbolKind.Case => "case",
      SymbolKind.Enum => "enum",
      SymbolKind.Trait => "trait",
      SymbolKind.TypeAlias => "type alias",
      SymbolKind.Struct => "struct",
      SymbolKind.Field => "field",
      SymbolKind.Function => "function",
      SymbolKind.Parameter => "parameter",
      _ => "variable",
    };

  // The program's own name under the cursor, and its declaration.
  private Target? FindTarget(string uri, string text, Lsp.Position position)
  {
    var path = PathOf(uri);
    foreach (var symbol in Pipeline.Analyze(text, path, ReadOpen).Symbols.Reverse())
    {
      if (symbol.Span.Start.File is null && NameSpan(text, symbol) is { } span && Contains(span, position))
      {
        return new Target(DeclarationOf(symbol, uri, path), symbol, span, text[span.Start.Index..span.End.Index]);
      }
    }

    return null;
  }

  private static Declaration DeclarationOf(SymbolInfo symbol, string uri, string? path)
  {
    var file = symbol.Definition.Start.File ?? path;
    return new Declaration(file is null ? uri : Path.GetFullPath(file), symbol.Definition.Start.Index);
  }

  // Just the name in a symbol's span, which may hold more (`common.Point`
  // where a struct is created through its module); null when it isn't
  // there, on one line.
  private static Span? NameSpan(string text, SymbolInfo symbol) =>
    symbol.Span.Start.Line != symbol.Span.End.Line ? null : Pipeline.WrittenName(text, symbol.Span, symbol.Name);

  // Every place, in the project's files, written for the declaration. A
  // trait's function and each impl's version of it are one name: renaming
  // one renames them all, or the impls would no longer fit the trait.
  private IEnumerable<Occurrence> Occurrences(string uri, string text, Declaration declaration)
  {
    var documents = ProjectDocuments(uri, text)
      .Select(d => (d.Uri, d.Path, d.Text, Analysis: Pipeline.Analyze(d.Text, d.Path, ReadOpen)))
      .ToList();
    var group = TraitFunctionGroup(documents, declaration);
    var seen = new HashSet<(string, int)>();
    foreach (var (documentUri, path, documentText, analysis) in documents)
    {
      foreach (var symbol in analysis.Symbols)
      {
        // A symbol whose span lies in another file is described there.
        if (symbol.Span.Start.File is not null
            || !group.Any(d => SameDeclaration(DeclarationOf(symbol, documentUri, path), d))
            || NameSpan(documentText, symbol) is not { } span
            || !seen.Add((documentUri, span.Start.Index)))
        {
          continue;
        }

        yield return new Occurrence(documentUri, span, documentText[span.Start.Index..span.End.Index],
          symbol.Span == symbol.Definition);
      }
    }
  }

  // The declaration, and when it is a trait's function or an impl's
  // version of one, the trait's and every impl's.
  private static List<Declaration> TraitFunctionGroup(
    List<(string Uri, string? Path, string Text, AnalysisResult Analysis)> documents, Declaration declaration)
  {
    var pairs = documents.SelectMany(d => d.Analysis.Implementations.SelectMany(impl => impl.TraitFunctions
        .Where(f => impl.Functions.ContainsKey(f.Key))
        .Select(f => (Trait: DeclarationAt(f.Value, d.Uri, d.Path),
          Impl: DeclarationAt(impl.Functions[f.Key], d.Uri, d.Path)))))
      .ToList();
    var found = pairs.Where(p => SameDeclaration(p.Trait, declaration) || SameDeclaration(p.Impl, declaration)).ToList();
    if (found.Count == 0)
    {
      return [declaration];
    }

    var trait = found[0].Trait;

    return [trait, .. pairs.Where(p => SameDeclaration(p.Trait, trait)).Select(p => p.Impl)];
  }

  private void HandleImplementation(JsonElement id, Envelope envelope)
  {
    var locations = TryGetPositionRequest(envelope, "implementation", out var uri, out var text, out var position)
      ? GetImplementations(uri, text, position)
      : null;
    Send(new Response<Location[]?>(id, locations), LspJsonContext.Default.ResponseLocationArray);
  }

  // From a call to a trait's function whose type is known, the function
  // it goes to; from a trait, every impl of it in the project; from a
  // trait's function (or a call to it on a T), every impl's version of it.
  private Location[]? GetImplementations(string uri, string text, Lsp.Position position)
  {
    var path = PathOf(uri);
    var analysis = Pipeline.Analyze(text, path, ReadOpen);
    if (analysis.ImplCalls.LastOrDefault(c => c.Call.Start.File is null && Contains(c.Call, position)) is { } call)
    {
      return [LocationOf(call.Target, uri)];
    }

    if (analysis.Symbols.LastOrDefault(s => s.Span.Start.File is null && Contains(s.Span, position)) is not
        { Kind: SymbolKind.Trait or SymbolKind.Function } symbol)
    {
      return null;
    }

    var declaration = DeclarationOf(symbol, uri, path);
    var found = new List<Location>();
    foreach (var (documentUri, documentPath, documentText) in ProjectDocuments(uri, text))
    {
      var document = documentUri == uri ? analysis : Pipeline.Analyze(documentText, documentPath, ReadOpen);
      foreach (var impl in document.Implementations)
      {
        if (symbol.Kind == SymbolKind.Trait)
        {
          if (SameDeclaration(DeclarationAt(impl.Trait, documentUri, documentPath), declaration))
          {
            found.Add(LocationOf(impl.Type, documentUri));
          }

          continue;
        }

        foreach (var (name, traitFunction) in impl.TraitFunctions)
        {
          if (SameDeclaration(DeclarationAt(traitFunction, documentUri, documentPath), declaration)
              && impl.Functions.TryGetValue(name, out var target))
          {
            found.Add(LocationOf(target, documentUri));
          }
        }
      }
    }

    return found.Count == 0 ? null : [.. found.DistinctBy(l => (l.Uri, l.Range.Start.Line, l.Range.Start.Character))];
  }

  private static Declaration DeclarationAt(Span span, string uri, string? path)
  {
    var file = span.Start.File ?? path;
    return new Declaration(file is null ? uri : Path.GetFullPath(file), span.Start.Index);
  }

  private static Location LocationOf(Span span, string uri) =>
    new(span.Start.File is { } file ? FileUri(file) : uri, ToRange(span));

  private static bool SameDeclaration(Declaration a, Declaration b) =>
    a.Index == b.Index && PathComparer.Equals(a.File, b.File);

  // The document first, then every other Fors file under its project's
  // root (the folder of its fors.project, or its own folder), skipping
  // bin, obj, build and hidden folders, as fors fmt does.
  private IEnumerable<(string Uri, string? Path, string Text)> ProjectDocuments(string uri, string text)
  {
    var path = PathOf(uri);
    yield return (uri, path, text);
    if (path is null)
    {
      yield break;
    }

    var current = Path.GetFullPath(path);
    var (root, depth) = ScanRootOf(current);
    foreach (var file in FilesUnder(root, depth))
    {
      if (PathComparer.Equals(Path.GetFullPath(file), current))
      {
        continue;
      }

      var open = _textDocuments.FirstOrDefault(d =>
        PathOf(d.Key) is { } openPath && PathComparer.Equals(Path.GetFullPath(openPath), Path.GetFullPath(file)));
      if (open.Key is not null)
      {
        yield return (open.Key, file, open.Value);
        continue;
      }

      string? fileText;
      try
      {
        fileText = File.ReadAllText(file);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        fileText = null;
      }

      if (fileText is not null)
      {
        yield return (FileUri(file), file, fileText);
      }
    }
  }

  // Where to look for a file's fellow files, and how deep: its project's
  // folder, all of it; without a project, its own folder and two levels
  // below (a scratch file in the home folder mustn't walk all of it).
  private static (string Root, int Depth) ScanRootOf(string path) =>
    Pipeline.FindProject(path) is { } project
      ? (Path.GetDirectoryName(project)!, int.MaxValue)
      : (Pipeline.ModuleRoot(path), 2);

  // At most so many files and folders, however big the tree is.
  private const int MaxFiles = 5_000;

  private const int MaxFolders = 20_000;

  private static IEnumerable<string> FilesUnder(string folder, int depth = int.MaxValue)
  {
    var files = 0;
    var folders = 0;
    var pending = new Stack<(string Folder, int Depth)>();
    pending.Push((folder, depth));
    while (pending.TryPop(out var next) && folders++ < MaxFolders)
    {
      List<string> found, children;
      try
      {
        found = [.. Directory.EnumerateFiles(next.Folder, "*.fors").Order(StringComparer.Ordinal)];
        children = [.. Directory.EnumerateDirectories(next.Folder).Order(StringComparer.Ordinal)];
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        continue;
      }

      foreach (var file in found)
      {
        if (files++ >= MaxFiles)
        {
          yield break;
        }

        yield return file;
      }

      if (next.Depth == 0)
      {
        continue;
      }

      // in reverse, so the stack gives them in order; a link to a folder
      // isn't followed, since it may lead back up
      foreach (var child in Enumerable.Reverse(children))
      {
        var name = Path.GetFileName(child);
        if (!name.StartsWith('.') && !SkippedFolders.Contains(name) && new DirectoryInfo(child).LinkTarget is null)
        {
          pending.Push((child, next.Depth - 1));
        }
      }
    }
  }

  private bool TryGetParams<T>(Envelope envelope, string name, JsonTypeInfo<T> type,
    [NotNullWhen(true)] out T? parameters) where T : class
  {
    parameters = null;
    try
    {
      parameters = envelope.Params?.Deserialize(type);
    }
    catch (JsonException ex)
    {
      Log(MessageType.Error, $"{name}: parse error ({ex.Message})");
      return false;
    }

    if (parameters is null)
    {
      Log(MessageType.Warning, $"{name}: missing params");
    }

    return parameters is not null;
  }

  private void SendError(JsonElement id, int code, string message) =>
    Send(new ResponseError(id, new ErrorResult(code, message)), LspJsonContext.Default.ResponseError);
}
