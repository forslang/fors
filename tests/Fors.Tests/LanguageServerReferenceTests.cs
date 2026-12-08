using System.Text;
using System.Text.Json;
using Fors.LanguageServer.Protocol;
using Server = Fors.LanguageServer.LanguageServer;

namespace Fors.Tests;

// Find all references and rename: every place written for the same
// declaration, in the document and in the other Fors files of its project.
public sealed class LanguageServerReferenceTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-refs-{Guid.NewGuid():N}");

  public LanguageServerReferenceTests() => Directory.CreateDirectory(_folder);

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  private string Write(string name, string text)
  {
    var file = Path.Combine(_folder, name);
    File.WriteAllText(file, text);
    return Fors.LanguageServer.Lsp.DiagnosticsMapper.FileUri(file);
  }

  private const string Initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""";

  private static string Json(string text) => JsonSerializer.Serialize(text);

  private static string DidOpen(string uri, string text) =>
    "{\"jsonrpc\":\"2.0\",\"method\":\"textDocument/didOpen\",\"params\":{\"textDocument\":{\"uri\":" + Json(uri)
    + ",\"languageId\":\"fors\",\"version\":1,\"text\":" + Json(text) + "}}}";

  private static string Request(int id, string method, string uri, int line, int character, string extra = "") =>
    "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"textDocument/" + method + "\",\"params\":{\"textDocument\":{\"uri\":"
    + Json(uri) + "},\"position\":{\"line\":" + line + ",\"character\":" + character + "}" + extra + "}}";

  private static string References(string uri, int line, int character, bool includeDeclaration = true) =>
    Request(20, "references", uri, line, character,
      ",\"context\":{\"includeDeclaration\":" + (includeDeclaration ? "true" : "false") + "}");

  private static string Rename(string uri, int line, int character, string newName) =>
    Request(21, "rename", uri, line, character, ",\"newName\":" + Json(newName));

  private static string PrepareRename(string uri, int line, int character) =>
    Request(22, "prepareRename", uri, line, character);

  // The response to the request with this id, after running the messages.
  private static JsonElement Response(int id, params string[] messages)
  {
    var input = new MemoryStream(Encoding.UTF8.GetBytes(string.Concat(messages.Select(m =>
      $"Content-Length: {Encoding.UTF8.GetByteCount(m)}\r\n\r\n{m}"))));
    var output = new MemoryStream();
    new Server(new MessageTransport(input, output), TextWriter.Null).Run();
    output.Position = 0;
    var transport = new MessageTransport(output, Stream.Null);
    while (transport.Read() is { } body)
    {
      var message = JsonDocument.Parse(body).RootElement;
      if (message.TryGetProperty("id", out var found) && found.ValueKind == JsonValueKind.Number && found.GetInt32() == id)
      {
        return message;
      }
    }

    throw new InvalidOperationException($"no response {id}");
  }

  private static (string Uri, int Line, int Start, int End)[] Places(JsonElement locations) =>
  [
    .. locations.EnumerateArray()
      .Select(l => (
        l.GetProperty("uri").GetString()!,
        l.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32(),
        l.GetProperty("range").GetProperty("start").GetProperty("character").GetInt32(),
        l.GetProperty("range").GetProperty("end").GetProperty("character").GetInt32()))
      .OrderBy(p => p.Item1, StringComparer.Ordinal).ThenBy(p => p.Item2).ThenBy(p => p.Item3)
  ];

  private static (string Uri, int Line, int Start, string NewText)[] Edits(JsonElement edit) =>
  [
    .. edit.GetProperty("changes").EnumerateObject()
      .SelectMany(document => document.Value.EnumerateArray().Select(e => (
        document.Name,
        e.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32(),
        e.GetProperty("range").GetProperty("start").GetProperty("character").GetInt32(),
        e.GetProperty("newText").GetString()!)))
      .OrderBy(e => e.Item1, StringComparer.Ordinal).ThenBy(e => e.Item2).ThenBy(e => e.Item3)
  ];

  [Fact]
  public void Initialize_AdvertisesReferencesAndRename()
  {
    var capabilities = Response(1, Initialize).GetProperty("result").GetProperty("capabilities");

    Assert.True(capabilities.GetProperty("referencesProvider").GetBoolean());
    Assert.True(capabilities.GetProperty("renameProvider").GetProperty("prepareProvider").GetBoolean());
  }

  [Fact]
  public void References_FindEveryUseInTheDocument()
  {
    const string text = "0 -> mut count\ncount + 1 => count\ncount >> print";
    var uri = Write("main.fors", text);

    var all = Response(20, Initialize, DidOpen(uri, text), References(uri, 2, 1));
    var uses = Response(20, Initialize, DidOpen(uri, text), References(uri, 2, 1, includeDeclaration: false));

    Assert.Equal([(uri, 0, 9, 14), (uri, 1, 0, 5), (uri, 1, 13, 18), (uri, 2, 0, 5)], Places(all.GetProperty("result")));
    Assert.Equal([(uri, 1, 0, 5), (uri, 1, 13, 18), (uri, 2, 0, 5)], Places(uses.GetProperty("result")));
  }

  [Fact]
  public void References_KeepShadowedNamesApart()
  {
    const string text = "1 -> x\nfn f(x: int): int { x }\nx >> f -> y";
    var uri = Write("main.fors", text);

    var result = Response(20, Initialize, DidOpen(uri, text), References(uri, 1, 20));

    Assert.Equal([(uri, 1, 5, 6), (uri, 1, 20, 21)], Places(result.GetProperty("result")));
  }

  private const string Common = "pub fn double(n: int): int { n * 2 }\npub struct Point { x: int }\n";

  [Fact]
  public void References_ReachTheProjectsOtherFiles()
  {
    var common = Write("common.fors", Common);
    var other = Write("other.fors", "use common.double -> d\n2 >> d >> print\n");
    const string text = "use common\n5 >> common.double >> print\n";
    var main = Write("main.fors", text);

    var result = Response(20, Initialize, DidOpen(main, text), References(main, 1, 14));

    Assert.Equal(
      new[] { (common, 0, 7, 13), (main, 1, 12, 18), (other, 0, 11, 17), (other, 0, 21, 22), (other, 1, 5, 6) }
        .OrderBy(p => p.Item1, StringComparer.Ordinal).ThenBy(p => p.Item2).ThenBy(p => p.Item3),
      Places(result.GetProperty("result")));
  }

  [Fact]
  public void Rename_ChangesEveryUseInTheDocument()
  {
    const string text = "0 -> mut count\ncount + 1 => count\ncount >> print";
    var uri = Write("main.fors", text);

    var result = Response(21, Initialize, DidOpen(uri, text), Rename(uri, 0, 10, "total"));

    Assert.Equal([(uri, 0, 9, "total"), (uri, 1, 0, "total"), (uri, 1, 13, "total"), (uri, 2, 0, "total")],
      Edits(result.GetProperty("result")));
  }

  [Fact]
  public void Rename_ChangesOtherFiles_ButLeavesARenameFromAUseAlone()
  {
    var common = Write("common.fors", Common);
    var other = Write("other.fors", "use common.double -> d\n2 >> d >> print\n");
    const string text = "use common\n5 >> common.double >> print\n";
    var main = Write("main.fors", text);

    var result = Response(21, Initialize, DidOpen(main, text), Rename(main, 1, 14, "twice"));

    Assert.Equal(
      new[] { (common, 0, 7, "twice"), (main, 1, 12, "twice"), (other, 0, 11, "twice") }
        .OrderBy(e => e.Item1, StringComparer.Ordinal).ThenBy(e => e.Item2),
      Edits(result.GetProperty("result")));
  }

  // Closing a module with unsaved text checks the files using it again,
  // against what is on disk.
  [Fact]
  public void ClosingAModule_ChecksItsUsersAgain()
  {
    var common = Write("common.fors", "pub fn double(n: int): int { n * 2 }\n");
    const string text = "use common\n5 >> common.double >> print\n";
    var main = Write("main.fors", text);
    var close = "{\"jsonrpc\":\"2.0\",\"method\":\"textDocument/didClose\",\"params\":{\"textDocument\":{\"uri\":"
                + Json(common) + "}}}";
    var messages = new[] { Initialize, DidOpen(main, text), DidOpen(common, "pub fn triple(n: int): int { n }\n"), close };
    var input = new MemoryStream(Encoding.UTF8.GetBytes(string.Concat(messages.Select(m =>
      $"Content-Length: {Encoding.UTF8.GetByteCount(m)}\r\n\r\n{m}"))));
    var output = new MemoryStream();
    new Server(new MessageTransport(input, output), TextWriter.Null).Run();
    output.Position = 0;
    var transport = new MessageTransport(output, Stream.Null);
    var forMain = new List<int>();
    while (transport.Read() is { } body)
    {
      var message = JsonDocument.Parse(body).RootElement;
      if (message.TryGetProperty("method", out var method) && method.GetString() == "textDocument/publishDiagnostics"
          && message.GetProperty("params").GetProperty("uri").GetString() == main)
      {
        forMain.Add(message.GetProperty("params").GetProperty("diagnostics").GetArrayLength());
      }
    }

    // clean, broken by the unsaved module, clean again once it is closed
    Assert.Equal([0, 1, 0], forMain);
  }

  // A trait's function and each impl's version of it are one name.
  [Theory]
  [InlineData(0, 17)] // at the trait
  [InlineData(1, 25)] // at the impl
  [InlineData(2, 6)] // at a call
  public void Rename_OfATraitsFunction_ChangesItsImpls(int line, int character)
  {
    const string text = """
      trait Show { fn show(v: Self): string }
      impl Show for int { fn show(n: int): string { "#{n}" } }
      1 >> show >> print
      """;
    var main = Write("main.fors", text);

    var result = Response(21, Initialize, DidOpen(main, text), Rename(main, line, character, "display"));

    Assert.Equal(
      new[] { (main, 0, 16, "display"), (main, 1, 23, "display"), (main, 2, 5, "display") },
      Edits(result.GetProperty("result")));
  }

  [Fact]
  public void Rename_OfAStructBroughtInUnderAnotherName_ChangesItsCreations()
  {
    Write("lib.fors", "pub struct Pair { left: int, right: string }\n");
    const string text = "use lib.{Pair -> P2}\nP2(left: 2, right: \"q\") -> pr\nfn f(p: P2): int { p.left }\npr >> f >> print\n";
    var main = Write("main.fors", text);

    var result = Response(21, Initialize, DidOpen(main, text), Rename(main, 0, 17, "Duo"));

    Assert.Equal(
      new[] { (main, 0, 17, "Duo"), (main, 1, 0, "Duo"), (main, 2, 8, "Duo") },
      Edits(result.GetProperty("result")));
  }

  [Fact]
  public void Rename_OfAStructCreatedThroughItsModule_ChangesOnlyTheName()
  {
    var common = Write("common.fors", Common);
    const string text = "use common\ncommon.Point(x: 1) -> p\n";
    var main = Write("main.fors", text);

    var result = Response(21, Initialize, DidOpen(main, text), Rename(main, 1, 8, "Place"));

    Assert.Equal(
      new[] { (common, 1, 11, "Place"), (main, 1, 7, "Place") }.OrderBy(e => e.Item1, StringComparer.Ordinal),
      Edits(result.GetProperty("result")));
  }

  [Theory]
  [InlineData("1x", "'1x' isn't a name: use letters, digits and '_', not starting with a digit")]
  [InlineData("for", "'for' is a keyword")]
  [InlineData("Count", "'Count' must start with a small letter or '_', as a variable's name does")]
  public void Rename_ToSomethingThatIsntAName_Fails(string newName, string message)
  {
    const string text = "0 -> count\ncount >> print";
    var uri = Write("main.fors", text);

    var error = Response(21, Initialize, DidOpen(uri, text), Rename(uri, 0, 6, newName)).GetProperty("error");

    Assert.Equal(-32803, error.GetProperty("code").GetInt32());
    Assert.Equal(message, error.GetProperty("message").GetString());
  }

  [Fact]
  public void Rename_OfACase_WantsACapital()
  {
    const string text = "enum E { A, B }\nA -> a";
    var uri = Write("main.fors", text);

    var error = Response(21, Initialize, DidOpen(uri, text), Rename(uri, 1, 0, "c")).GetProperty("error");

    Assert.Equal("'c' must start with a capital letter, as a case's name does", error.GetProperty("message").GetString());
  }

  [Fact]
  public void PrepareRename_GivesTheNamesRange()
  {
    const string text = "0 -> count\ncount >> print";
    var uri = Write("main.fors", text);

    var result = Response(22, Initialize, DidOpen(uri, text), PrepareRename(uri, 1, 3)).GetProperty("result");

    Assert.Equal("count", result.GetProperty("placeholder").GetString());
    Assert.Equal(0, result.GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());
    Assert.Equal(5, result.GetProperty("range").GetProperty("end").GetProperty("character").GetInt32());
  }

  [Theory]
  [InlineData("Ok(1) -> r", 0, 1, "'Ok' belongs to the standard library and can't be renamed")]
  [InlineData("1 >> print", 0, 7, "there is no name of the program's own here to rename")]
  [InlineData("1 -> x", 0, 0, "there is no name of the program's own here to rename")]
  public void PrepareRename_RefusesWhatCantBeRenamed(string text, int line, int character, string message)
  {
    var uri = Write("main.fors", text);

    var error = Response(22, Initialize, DidOpen(uri, text), PrepareRename(uri, line, character)).GetProperty("error");

    Assert.Equal(message, error.GetProperty("message").GetString());
  }

  // Quick fixes: the fixes the compiler attached to the problems in range.

  private static string CodeAction(string uri, int line, int start, int end) =>
    "{\"jsonrpc\":\"2.0\",\"id\":23,\"method\":\"textDocument/codeAction\",\"params\":{\"textDocument\":{\"uri\":"
    + Json(uri) + "},\"range\":{\"start\":{\"line\":" + line + ",\"character\":" + start + "},\"end\":{\"line\":"
    + line + ",\"character\":" + end + "}},\"context\":{\"diagnostics\":[]}}}";

  [Fact]
  public void Initialize_AdvertisesQuickFixes()
  {
    var provider = Response(1, Initialize).GetProperty("result").GetProperty("capabilities")
      .GetProperty("codeActionProvider");

    Assert.Equal(["quickfix"], provider.GetProperty("codeActionKinds").EnumerateArray().Select(k => k.GetString()));
  }

  [Fact]
  public void CodeActions_OfferTheFixes_ThePreferredFirst()
  {
    const string text = "\"a\" >> lines -> ls\nls >> print";
    var uri = Write("main.fors", text);

    var actions = Response(23, Initialize, DidOpen(uri, text), CodeAction(uri, 0, 9, 9)).GetProperty("result")
      .EnumerateArray().ToArray();

    Assert.Equal(["Write 'std.strings.lines'", "Add 'use std.strings.lines'"],
      actions.Select(a => a.GetProperty("title").GetString()));
    Assert.All(actions, a => Assert.Equal("quickfix", a.GetProperty("kind").GetString()));
    Assert.Equal([true, false], actions.Select(a => a.GetProperty("isPreferred").GetBoolean()));
    Assert.Equal("'lines' is not defined (did you mean 'std.strings.lines'?)",
      actions[0].GetProperty("diagnostics")[0].GetProperty("message").GetString());
    Assert.Equal([(uri, 0, 7, "std.strings.lines")], Edits(actions[0].GetProperty("edit")));
    Assert.Equal([(uri, 0, 0, "use std.strings.lines\n\n")], Edits(actions[1].GetProperty("edit")));
  }

  [Fact]
  public void CodeActions_AwayFromAProblem_AreNone()
  {
    const string text = "\"a\" >> lines -> ls\nls >> print";
    var uri = Write("main.fors", text);

    Assert.Empty(Response(23, Initialize, DidOpen(uri, text), CodeAction(uri, 1, 0, 2)).GetProperty("result")
      .EnumerateArray());
  }

  [Fact]
  public void CodeActions_IncludeWarnings()
  {
    const string text = "fn f(x: int) { 1 >> print }\n1 >> f";
    var uri = Write("main.fors", text);

    var action = Assert.Single(Response(23, Initialize, DidOpen(uri, text), CodeAction(uri, 0, 5, 6))
      .GetProperty("result").EnumerateArray());

    Assert.Equal("Rename to '_x'", action.GetProperty("title").GetString());
  }

  // workspace/symbol: every Fors file's outline in the workspace's folders.

  private string InitializeIn(string folder) =>
    "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"workspaceFolders\":[{\"uri\":"
    + Json(Fors.LanguageServer.Lsp.DiagnosticsMapper.FileUri(folder)) + ",\"name\":\"w\"}]}}";

  private static string WorkspaceSymbol(string query) =>
    "{\"jsonrpc\":\"2.0\",\"id\":24,\"method\":\"workspace/symbol\",\"params\":{\"query\":" + Json(query) + "}}";

  private static (string Name, int Kind, string? Container, string Uri)[] Symbols(JsonElement response) =>
  [
    .. response.GetProperty("result").EnumerateArray()
      .Select(s => (
        s.GetProperty("name").GetString()!,
        s.GetProperty("kind").GetInt32(),
        s.TryGetProperty("containerName", out var container) ? container.GetString() : null,
        s.GetProperty("location").GetProperty("uri").GetString()!))
      .OrderBy(s => s.Item1, StringComparer.Ordinal)
  ];

  [Fact]
  public void Initialize_AdvertisesWorkspaceSymbols()
  {
    Assert.True(Response(1, Initialize).GetProperty("result").GetProperty("capabilities")
      .GetProperty("workspaceSymbolProvider").GetBoolean());
  }

  [Fact]
  public void WorkspaceSymbols_FindNamesInEveryFile()
  {
    var common = Write("common.fors", "pub fn double(n: int): int { n * 2 }\nstruct Point { x: int }\n");
    Directory.CreateDirectory(Path.Combine(_folder, "days"));
    var day = Write(Path.Combine("days", "day1.fors"), "enum Dir { Up, Down }\n5 -> limit\n");

    var symbols = Symbols(Response(24, InitializeIn(_folder), WorkspaceSymbol("")));

    Assert.Equal(
    [
      ("Dir", 10, null, day), ("Down", 22, "Dir", day), ("Point", 23, null, common), ("Up", 22, "Dir", day),
      ("double", 12, null, common), ("limit", 13, null, day), ("x", 8, "Point", common),
    ], symbols);
  }

  [Theory]
  [InlineData("dbl", new[] { "double" })]
  [InlineData("PNT", new[] { "Point" })]
  [InlineData("o", new[] { "Down", "Point", "double" })]
  [InlineData("zz", new string[0])]
  public void WorkspaceSymbols_MatchTheQueryLettersInOrder(string query, string[] names)
  {
    Write("common.fors", "pub fn double(n: int): int { n * 2 }\nstruct Point { x: int }\nenum Dir { Up, Down }\n");

    Assert.Equal(names, Symbols(Response(24, InitializeIn(_folder), WorkspaceSymbol(query))).Select(s => s.Name));
  }

  [Fact]
  public void WorkspaceSymbols_UseTheEditorsTextAndTheOpenFilesProjects()
  {
    var uri = Write("main.fors", "fn old_name() { }\n");
    const string text = "fn new_name() { }\n";

    var symbols = Symbols(Response(24, Initialize, DidOpen(uri, text), WorkspaceSymbol("name")));

    Assert.Equal([("new_name", 12, null, uri)], symbols);
  }

  // Go-to-implementation: from a call whose type is known, the function it
  // goes to (the impl's, or the trait's default body); from a trait or its
  // function, every impl in the project.

  private const string Shapes = """
    pub trait Show {
      fn show(value: Self): string
      fn shout(value: Self): string { (value >> show) ++ "!" }
    }
    pub struct Point { x: int }
    impl Show for Point {
      fn show(p: Point): string { "P" }
    }
    """;

  private const string Main = """
    use shapes
    use shapes.Show
    struct Pet { name: string }
    impl Show for Pet {
      fn show(p: Pet): string { p.name }
    }
    Pet(name: "Rex") >> show >> print
    Pet(name: "Rex") >> shout >> print
    fn all[T: Show](xs: [T]): [string] { xs >> std.lists.map(fn(x) { x >> show }) }
    """;

  private static (string, int, int, int)[] Sorted(params (string, int, int, int)[] places) =>
    [.. places.OrderBy(p => p.Item1, StringComparer.Ordinal).ThenBy(p => p.Item2).ThenBy(p => p.Item3)];

  private static string Implementation(string uri, int line, int character) =>
    Request(23, "implementation", uri, line, character);

  private (string Shapes, string Main) WriteShapes() => (Write("shapes.fors", Shapes), Write("main.fors", Main));

  [Fact]
  public void FromACall_GoesToTheImplsFunction()
  {
    var (_, main) = WriteShapes();

    var places = Places(Response(23, Initialize, DidOpen(main, Main), Implementation(main, 6, 22))
      .GetProperty("result"));

    Assert.Equal([(main, 4, 5, 9)], places);
  }

  [Fact]
  public void FromACallToADefault_GoesToTheDefaultBody()
  {
    var (shapes, main) = WriteShapes();

    var places = Places(Response(23, Initialize, DidOpen(main, Main), Implementation(main, 7, 22))
      .GetProperty("result"));

    Assert.Equal([(shapes, 2, 5, 10)], places);
  }

  [Fact]
  public void FromATrait_ListsEveryImplInTheProject()
  {
    var (shapes, main) = WriteShapes();

    var places = Places(Response(23, Initialize, DidOpen(shapes, Shapes), Implementation(shapes, 0, 11))
      .GetProperty("result"));

    Assert.Equal(Sorted((main, 3, 14, 17), (shapes, 5, 14, 19)), places);
  }

  [Fact]
  public void FromATraitsFunction_ListsEveryImplsVersion()
  {
    var (shapes, main) = WriteShapes();

    var places = Places(Response(23, Initialize, DidOpen(shapes, Shapes), Implementation(shapes, 1, 6))
      .GetProperty("result"));

    Assert.Equal(Sorted((main, 4, 5, 9), (shapes, 6, 5, 9)), places);
  }

  // On a T the call could go to any impl, so all are listed.
  [Fact]
  public void FromACallOnAT_ListsEveryImpl()
  {
    var (shapes, main) = WriteShapes();

    var places = Places(Response(23, Initialize, DidOpen(main, Main), Implementation(main, 8, 71))
      .GetProperty("result"));

    Assert.Equal(Sorted((main, 4, 5, 9), (shapes, 6, 5, 9)), places);
  }

  [Fact]
  public void AnythingElse_HasNoImplementation()
  {
    var (_, main) = WriteShapes();

    var result = Response(23, Initialize, DidOpen(main, Main), Implementation(main, 2, 8)).GetProperty("result");

    Assert.Equal(JsonValueKind.Null, result.ValueKind);
  }

  // A quick fix's edits to one document, applied to its text.
  private static string Applied(string text, JsonElement action, string uri)
  {
    static int Offset(string text, JsonElement position)
    {
      var line = position.GetProperty("line").GetInt32();
      var index = 0;
      for (var i = 0; i < line; i++)
      {
        index = text.IndexOf('\n', index) + 1;
      }

      return index + position.GetProperty("character").GetInt32();
    }

    var edits = action.GetProperty("edit").GetProperty("changes").GetProperty(uri).EnumerateArray()
      .Select(e => (Start: Offset(text, e.GetProperty("range").GetProperty("start")),
        End: Offset(text, e.GetProperty("range").GetProperty("end")), Text: e.GetProperty("newText").GetString()!))
      .OrderByDescending(e => e.Start);
    foreach (var (start, end, newText) in edits)
    {
      text = text[..start] + newText + text[end..];
    }

    return text;
  }

  private JsonElement ActionAt(string text, int line, int character, string title)
  {
    var uri = Write("main.fors", text);
    return Response(23, Initialize, DidOpen(uri, text), CodeAction(uri, line, character, character))
      .GetProperty("result").EnumerateArray().Single(a => a.GetProperty("title").GetString() == title);
  }

  [Theory]
  [InlineData("use std.strings\nuse std.math\n\n1 >> math.abs >> print", 0, 9, "use std.math\n\n1 >> math.abs >> print")]
  [InlineData("use std.math\nuse std.strings\n\n1 >> math.abs >> print", 1, 9, "use std.math\n\n1 >> math.abs >> print")]
  [InlineData("use std.strings.{trim, lines}\n\"a\" >> trim >> print", 0, 24, "use std.strings.{trim}\n\"a\" >> trim >> print")]
  [InlineData("use std.strings.{lines, trim}\n\"a\" >> trim >> print", 0, 18, "use std.strings.{trim}\n\"a\" >> trim >> print")]
  [InlineData("use std.strings.{lines}\n\"a\" >> print", 0, 18, "\"a\" >> print")]
  public void AnUnusedUse_IsRemoved(string text, int line, int character, string expected)
  {
    var uri = Write("main.fors", text);
    var action = ActionAt(text, line, character, "Remove the unused use");

    Assert.True(action.GetProperty("isPreferred").GetBoolean());
    Assert.Equal(expected, Applied(text, action, uri));
  }

  // A private name of the program's own module: made pub there, an edit to
  // the module's file.
  [Theory]
  [InlineData("fn helper(): int { 1 }\n", "use common\ncommon.helper() >> print", 1, 8, "pub fn helper(): int { 1 }\n")]
  [InlineData("3 -> limit\n", "use common.limit\nlimit >> print", 0, 12, "3 -> pub limit\n")]
  [InlineData("struct P { x: int }\n", "use common.P\nP(x: 1) >> print", 0, 11, "pub struct P { x: int }\n")]
  public void APrivateName_IsMadePubInItsModule(string module, string text, int line, int character, string expected)
  {
    var common = Write("common.fors", module);
    var action = ActionAt(text, line, character, "Make '" + (module.Contains("helper") ? "helper" : module.Contains("limit") ? "limit" : "P")
      + "' pub in common");

    Assert.Equal(expected, Applied(module, action, common));
  }

  // A module of the program's own the file doesn't use yet: the fix adds
  // the use, though the module isn't loaded.
  [Fact]
  public void AnOwnModuleNotUsedYet_GetsItsUseAdded()
  {
    Write("utils.fors", "pub fn twice(n: int): int { n * 2 }\n");
    const string text = "5 >> utils.twice >> print";
    var uri = Write("main.fors", text);

    var action = ActionAt(text, 0, 7, "Add 'use utils'");

    Assert.Equal("use utils\n\n5 >> utils.twice >> print", Applied(text, action, uri));
  }
}

