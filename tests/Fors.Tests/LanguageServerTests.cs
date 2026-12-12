using System.Text;
using System.Text.Json;
using Fors.LanguageServer.Protocol;
using Server = Fors.LanguageServer.LanguageServer;

namespace Fors.Tests;

// The server's lifecycle as a client sees it: framed messages go in
// through a MemoryStream, and the responses are read back with the same
// MessageTransport the server writes them with.
public class LanguageServerTests
{
  private const string Initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""";

  private const string Shutdown = """{"jsonrpc":"2.0","id":2,"method":"shutdown"}""";

  private const string Exit = """{"jsonrpc":"2.0","method":"exit"}""";

  // Responses holds everything the server wrote except its log lines
  // (window/logMessage), which go into LogMessages; Log is all of the log,
  // stderr and those lines alike.
  private sealed record Session(
    int ExitCode,
    JsonElement[] Responses,
    string Log,
    (int Type, string Message)[] LogMessages);

  private static string Frame(string json) => $"Content-Length: {Encoding.UTF8.GetByteCount(json)}\r\n\r\n{json}";

  // Each message handled as if none came after it: what the server skips
  // when later ones wait has tests of its own (RunReadingAhead).
  private static Session Run(params string[] messages) => Run(lookAhead: false, messages);

  private static Session RunReadingAhead(params string[] messages) => Run(lookAhead: true, messages);

  private static Session Run(bool lookAhead, string[] messages)
  {
    var input = new MemoryStream(Encoding.UTF8.GetBytes(string.Concat(messages.Select(Frame))));
    var output = new MemoryStream();
    var log = new StringWriter();

    var exitCode = new Server(new MessageTransport(input, output), log)
    {
      LookAhead = lookAhead,
      ReadAllFirst = lookAhead,
    }.Run();

    output.Position = 0;
    var reader = new MessageTransport(output, new MemoryStream());
    var responses = new List<JsonElement>();
    while (reader.Read() is { } response)
    {
      responses.Add(JsonDocument.Parse(response).RootElement.Clone());
    }

    var logMessages = responses
      .Where(IsLogMessage)
      .Select(r => r.GetProperty("params"))
      .Select(p => (p.GetProperty("type").GetInt32(), p.GetProperty("message").GetString()!))
      .ToArray();
    var fullLog = string.Concat(log.ToString(), string.Join("", logMessages.Select(m => m.Item2 + "\n")));
    return new Session(exitCode, [.. responses.Where(r => !IsLogMessage(r))], fullLog, logMessages);
  }

  private static bool IsLogMessage(JsonElement message) =>
    message.TryGetProperty("method", out var method) && method.GetString() == "window/logMessage";

  private static JsonElement Single(params string[] messages) => Assert.Single(Run(messages).Responses);

  // The answer to a request sent after initialize, which every request
  // but initialize needs first.
  private static JsonElement AfterInitialize(string request)
  {
    var responses = Run(Initialize, request).Responses;
    Assert.Equal(2, responses.Length);
    return responses[1];
  }

  private static string Request(object id, string method) =>
    $$"""{"jsonrpc":"2.0","id":{{JsonSerializer.Serialize(id)}},"method":"{{method}}"}""";

  private static int TextDocumentSync(JsonElement response) =>
    response.GetProperty("result").GetProperty("capabilities").GetProperty("textDocumentSync").GetInt32();

  private static int ErrorCode(JsonElement response) =>
    response.GetProperty("error").GetProperty("code").GetInt32();

  [Fact]
  public void Initialize_AnswersWithTheCapabilities()
  {
    var response = Single(Initialize);

    Assert.Equal(1, response.GetProperty("id").GetInt32());
    Assert.Equal(1, TextDocumentSync(response));
    Assert.False(response.TryGetProperty("error", out _));
  }

  [Theory]
  [InlineData(Initialize)]
  [InlineData(Shutdown)]
  [InlineData("""{"jsonrpc":"2.0","id":1,"method":"textDocument/hover"}""")]
  [InlineData("not json")]
  public void EveryResponse_HasTheJsonRpcVersion(string message)
  {
    var response = AfterInitialize(message);

    Assert.Equal("2.0", response.GetProperty("jsonrpc").GetString());
  }

  // JSON-RPC ids may be numbers or strings and must come back exactly as
  // they were sent.
  [Theory]
  [InlineData("0")]
  [InlineData("7")]
  [InlineData("-3")]
  [InlineData("9223372036854775808")]
  [InlineData("\"abc\"")]
  [InlineData("\"\"")]
  [InlineData("\"räksmörgås 👋\"")]
  public void Response_HasTheRequestsId(string id)
  {
    var response = Single($$"""{"jsonrpc":"2.0","id":{{id}},"method":"initialize"}""");

    Assert.Equal(JsonDocument.Parse(id).RootElement.ToString(), response.GetProperty("id").ToString());
    Assert.Equal(JsonDocument.Parse(id).RootElement.ValueKind, response.GetProperty("id").ValueKind);
  }

  [Fact]
  public void Shutdown_AnswersWithANullResult()
  {
    var response = AfterInitialize(Shutdown);

    Assert.Equal(2, response.GetProperty("id").GetInt32());
    Assert.True(response.TryGetProperty("result", out var result), "a response needs a result, even a null one");
    Assert.Equal(JsonValueKind.Null, result.ValueKind);
  }

  [Fact]
  public void Requests_AreAnsweredInOrder()
  {
    var responses = Run(
      Initialize,
      """{"jsonrpc":"2.0","id":"a","method":"unknown"}""",
      Shutdown).Responses;

    Assert.Equal(["1", "a", "2"], responses.Select(r => r.GetProperty("id").ToString()));
  }

  [Fact]
  public void ExitAfterShutdown_EndsWithZero()
  {
    Assert.Equal(0, Run(Initialize, Shutdown, Exit).ExitCode);
  }

  [Fact]
  public void ExitWithoutShutdown_EndsWithOne()
  {
    Assert.Equal(1, Run(Initialize, Exit).ExitCode);
  }

  [Fact]
  public void Exit_StopsReading()
  {
    var session = Run(Initialize, Shutdown, Exit, """{"jsonrpc":"2.0","id":9,"method":"initialize"}""");

    Assert.Equal(["1", "2"], session.Responses.Select(r => r.GetProperty("id").ToString()));
    Assert.Equal(0, session.ExitCode);
  }

  // A client that disappears without sending exit: the input simply ends.
  [Fact]
  public void EndOfInputAfterShutdown_EndsWithZero()
  {
    Assert.Equal(0, Run(Initialize, Shutdown).ExitCode);
  }

  [Fact]
  public void EndOfInputWithoutShutdown_EndsWithOne()
  {
    Assert.Equal(1, Run(Initialize).ExitCode);
  }

  [Fact]
  public void EmptyInput_EndsWithOneAndAnswersNothing()
  {
    var session = Run();

    Assert.Equal(1, session.ExitCode);
    Assert.Empty(session.Responses);
  }

  [Theory]
  [InlineData("fors/notAMethod")]
  [InlineData("exit")]
  [InlineData("Initialize")]
  [InlineData("")]
  public void AnUnknownRequest_IsMethodNotFound(string method)
  {
    var response = AfterInitialize(Request(4, method));

    Assert.Equal(4, response.GetProperty("id").GetInt32());
    Assert.Equal(-32601, ErrorCode(response));
    Assert.False(response.TryGetProperty("result", out _));
  }

  // Before initialize, the only request the server answers normally is
  // initialize itself; anything else is -32002 with the request's id.
  [Theory]
  [InlineData("shutdown")]
  [InlineData("textDocument/hover")]
  [InlineData("unknown")]
  public void ARequestBeforeInitialize_IsNotInitialized(string method)
  {
    var response = Single(Request(4, method));

    Assert.Equal(-32002, ErrorCode(response));
    Assert.Equal(4, response.GetProperty("id").GetInt32());
    Assert.False(response.TryGetProperty("result", out _));
  }

  [Fact]
  public void ARefusedRequest_DoesNotInitialize()
  {
    var responses = Run(Request(1, "textDocument/hover"), Request(2, "textDocument/hover"), Initialize).Responses;

    Assert.Equal([-32002, -32002], responses[..2].Select(ErrorCode));
    Assert.True(responses[2].TryGetProperty("result", out _));
  }

  // A shutdown that was refused before initialize isn't a shutdown either.
  [Fact]
  public void ARefusedShutdown_DoesNotCount()
  {
    Assert.Equal(1, Run(Shutdown, Exit).ExitCode);
  }

  [Fact]
  public void ExitBeforeInitialize_EndsWithOne()
  {
    var session = Run(Exit, Initialize);

    Assert.Equal(1, session.ExitCode);
    Assert.Empty(session.Responses);
  }

  // After shutdown, every request is refused with -32600 until exit.
  [Theory]
  [InlineData("initialize")]
  [InlineData("shutdown")]
  [InlineData("textDocument/hover")]
  public void ARequestAfterShutdown_IsAnInvalidRequest(string method)
  {
    var responses = Run(Initialize, Shutdown, Request("late", method)).Responses;

    Assert.Equal(3, responses.Length);
    Assert.Equal(-32600, ErrorCode(responses[2]));
    Assert.Equal("late", responses[2].GetProperty("id").GetString());
  }

  [Fact]
  public void ExitAfterARefusedRequest_StillEndsWithZero()
  {
    var session = Run(Initialize, Shutdown, Request(3, "textDocument/hover"), Exit);

    Assert.Equal(3, session.Responses.Length);
    Assert.Equal(0, session.ExitCode);
  }

  // Notifications have no id and are never answered, even when the server
  // doesn't know them.
  [Theory]
  [InlineData("initialized")]
  [InlineData("textDocument/didOpen")]
  [InlineData("$/cancelRequest")]
  [InlineData("shutdown")]
  public void ANotification_IsNotAnswered(string method)
  {
    var session = Run($$$"""{"jsonrpc":"2.0","method":"{{{method}}}","params":{}}""", Initialize);

    Assert.Equal(["1"], session.Responses.Select(r => r.GetProperty("id").ToString()));
  }

  // shutdown sent as a notification is not a shutdown.
  [Fact]
  public void ShutdownAsANotification_DoesNotCount()
  {
    Assert.Equal(1, Run("""{"jsonrpc":"2.0","method":"shutdown"}""", Exit).ExitCode);
  }

  [Theory]
  [InlineData("not json")]
  [InlineData("{")]
  [InlineData("""{"id":1,"method":"initialize" """)]
  [InlineData("")]
  public void BrokenJson_IsAParseErrorWithANullId(string message)
  {
    var response = Single(message);

    Assert.Equal(-32700, ErrorCode(response));
    Assert.Equal(JsonValueKind.Null, response.GetProperty("id").ValueKind);
  }

  [Fact]
  public void ARequestWithoutAMethod_IsAnInvalidRequestWithItsId()
  {
    var response = Single("""{"jsonrpc":"2.0","id":5,"params":{}}""");

    Assert.Equal(-32600, ErrorCode(response));
    Assert.Equal(5, response.GetProperty("id").GetInt32());
  }

  [Fact]
  public void JsonNull_IsAnInvalidRequest()
  {
    Assert.Equal(-32600, ErrorCode(Single("null")));
  }

  [Fact]
  public void AfterAnError_TheServerKeepsGoing()
  {
    var session = Run("not json", """{"jsonrpc":"2.0","id":5}""", Initialize, Shutdown, Exit);

    Assert.Equal(4, session.Responses.Length);
    Assert.Equal(1, session.Responses[2].GetProperty("id").GetInt32());
    Assert.Equal(0, session.ExitCode);
  }

  // Unknown fields, such as params on shutdown or the client's whole
  // capability list on initialize, are ignored.
  [Fact]
  public void UnknownFields_AreIgnored()
  {
    const string message =
      """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"processId":42,"capabilities":{"x":[1]}},"extra":1}""";

    var response = Single(message);

    Assert.Equal(1, TextDocumentSync(response));
  }

  [Fact]
  public void EveryMessage_IsLoggedByItsMethod()
  {
    var log = Run(Initialize, "not json", Exit).Log;

    Assert.Contains("received initialize (id 1,", log);
    Assert.Contains("not json", log);
    Assert.Contains("received exit (", log);
  }

  // With full sync, a didChange holds the whole file, so logging it on
  // every keystroke would flood the output.
  [Fact]
  public void ADocumentsText_IsNotLogged()
  {
    var log = Run(Initialize, DidOpen("\"some_marker_text\" >> print")).Log;

    Assert.DoesNotContain("some_marker_text", log);
    Assert.Contains("received textDocument/didOpen (", log);
  }

  // After initialize, the log goes to the client as window/logMessage, with
  // a level for each line.
  [Fact]
  public void AfterInitialize_TheLogIsSentWithLevels()
  {
    var session = Run(Initialize, DidOpen("1"), DidChange("2", uri: "file:///home/fors/other.fors"));

    Assert.Contains((4, $"didOpen: opened {Uri} (1 chars)"), session.LogMessages);
    Assert.Contains((2, "didChange: ignored file:///home/fors/other.fors: not opened"), session.LogMessages);
    Assert.All(session.LogMessages.Where(m => m.Message.StartsWith("received")), m => Assert.Equal(4, m.Type));
  }

  [Fact]
  public void BrokenParams_AreLoggedAsErrors()
  {
    var request = """{"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":5}}""";

    var message = Assert.Single(Run(Initialize, request).LogMessages, m => m.Message.StartsWith("didOpen"));

    Assert.Equal(1, message.Type);
    Assert.StartsWith("didOpen: parse error", message.Message);
  }

  // Before initialize is answered the protocol allows no notifications, so
  // the log goes to stderr, with its level in front.
  [Fact]
  public void BeforeInitialize_TheLogGoesToStderr()
  {
    var session = Run(DidOpen("1"), Initialize);

    Assert.Contains("[log] received textDocument/didOpen (", session.Log);
    Assert.Contains("[warning] dropped textDocument/didOpen: not initialized", session.Log);
    Assert.Contains("[log] received initialize (id 1,", session.Log);
    Assert.DoesNotContain(session.LogMessages, m => m.Message.Contains("initialize"));
  }

  [Fact]
  public void AnInvalidMessage_IsLoggedAsAnErrorAndCutShort()
  {
    var text = new string('x', 1000);

    var message = Assert.Single(Run(Initialize, text).LogMessages, m => m.Type == 1);

    Assert.StartsWith("parse error", message.Message);
    Assert.EndsWith("… (1000 chars)", message.Message);
    Assert.True(message.Message.Length < 400);
  }

  // The protocol owns the output stream, so nothing else may be written to
  // it: the log goes to its own writer.
  [Fact]
  public void TheLog_StaysOutOfTheOutput()
  {
    var session = Run(Initialize, Shutdown, Exit);

    Assert.Equal(2, session.Responses.Length);
    Assert.NotEmpty(session.Log);
  }

  // Inlay hints: the type a pipe stage gives, after each stage that ends
  // its line in a pipe written over several lines.

  private static string InlayHintRequest(int startLine = 0, int endLine = 1000, string uri = Uri) =>
    """{"jsonrpc":"2.0","id":12,"method":"textDocument/inlayHint","params":{"textDocument":{"uri":""" +
    Json(uri) +
    $$"""},"range":{"start":{"line":{{startLine}},"character":0},"end":{"line":{{endLine}},"character":0""" +
    "}}}}";

  private static (int Line, int Character, string Label)[] HintsIn(string text, int startLine = 0,
    int endLine = 1000)
  {
    var result = ResultOf(Run(Initialize, DidOpen(text), InlayHintRequest(startLine, endLine)), 12);
    return
    [
      .. result.EnumerateArray().Select(h => (
        h.GetProperty("position").GetProperty("line").GetInt32(),
        h.GetProperty("position").GetProperty("character").GetInt32(),
        h.GetProperty("label").GetString()!))
    ];
  }

  [Fact]
  public void Initialize_AdvertisesInlayHints()
  {
    var capabilities = Single(Initialize).GetProperty("result").GetProperty("capabilities");

    Assert.True(capabilities.GetProperty("inlayHintProvider").GetBoolean());
  }

  [Fact]
  public void APipeOverSeveralLines_GetsTheTypeAfterEachStage()
  {
    const string text = """
                        "1 2 3"
                          >> std.strings.words
                          >> for x { x >> int }
                          >> std.lists.sum
                          -> total
                        """;

    Assert.Equal([(1, 22, "[string]"), (2, 23, "[int]"), (3, 18, "int")], HintsIn(text));
  }

  [Fact]
  public void AHint_IsATypeHintWithSpaceBeforeIt()
  {
    var result = ResultOf(Run(Initialize, DidOpen("5\n  >> string\n"), InlayHintRequest()), 12);

    var hint = Assert.Single(result.EnumerateArray());
    Assert.Equal(1, hint.GetProperty("kind").GetInt32());
    Assert.True(hint.GetProperty("paddingLeft").GetBoolean());
  }

  [Theory]
  [InlineData("\"a\" >> print")]
  [InlineData("1 >> string >> std.strings.chars")]
  [InlineData("[1, 2] >> for x {\n  x * 2\n} >> std.lists.sum")]
  public void APipeOnOneLine_GetsNoHints(string text)
  {
    Assert.Empty(HintsIn(text));
  }

  // A name bound without a type gets its type after it, unless its value
  // shows the type itself or the stage before it already has a hint.

  [Fact]
  public void ABoundName_GetsItsTypeAfterIt()
  {
    var hint = Assert.Single(ResultOf(Run(Initialize, DidOpen("1 >> string -> s"), InlayHintRequest()), 12).EnumerateArray());

    Assert.Equal(": string", hint.GetProperty("label").GetString());
    Assert.Equal(0, hint.GetProperty("position").GetProperty("line").GetInt32());
    Assert.Equal(16, hint.GetProperty("position").GetProperty("character").GetInt32());
    Assert.False(hint.GetProperty("paddingLeft").GetBoolean());
  }

  [Theory]
  [InlineData("[1, 2] -> mut xs\n(xs, \"a\") -> (ys, s)", new[] { "0:16:[int]", "1:16:[int]", "1:19:string" })]
  [InlineData("fn f(n: int) {\n  n * 2 -> doubled\n  doubled >> print\n}\n1 >> f", new[] { "1:18:int" })]
  [InlineData("\" a,b \" >> std.strings.trim -> clean >> std.strings.split(\",\") -> parts", new[] { "0:36:string", "0:71:[string]" })]
  public void BoundNames_GetHints(string text, string[] hints)
  {
    Assert.Equal(hints, HintsIn(text).Select(h => $"{h.Line}:{h.Character}:{h.Label.TrimStart(':', ' ')}"));
  }

  [Theory]
  [InlineData("5 -> n")]
  [InlineData("\"a {1}\" -> s")]
  [InlineData("-1 -> n")]
  [InlineData("struct P { x: int }\nP(x: 1) -> p")]
  [InlineData("[1] -> xs: [int]")]
  [InlineData("none -> mut best")]
  public void AnObviousOrWrittenType_GetsNoHint(string text)
  {
    Assert.Empty(HintsIn(text));
  }

  [Fact]
  public void ABindAfterAHintedStage_GetsNoSecondHint()
  {
    const string text = "\"1 2\"\n  >> std.strings.words\n  >> std.lists.map(int)\n  -> numbers";

    Assert.Equal([(1, 22, "[string]"), (2, 23, "[int]")], HintsIn(text));
  }

  [Fact]
  public void TheFirstStage_GetsAHintWhenTheFlowGoesOnBelow()
  {
    Assert.Equal([(0, 13, "string"), (1, 22, "[string]")], HintsIn("\"a\" >> string\n  >> std.strings.chars\n"));
  }

  [Fact]
  public void AStageFollowedByAComment_StillGetsItsHint()
  {
    Assert.Equal([(1, 11, "string")], HintsIn("\"a\"\n  >> string # text\n  -> s"));
  }

  [Fact]
  public void BlankAndCommentLines_DontEndTheFlow()
  {
    Assert.Equal([(0, 13, "string")], HintsIn("\"a\" >> string\n\n# note\n  -> s"));
  }

  [Fact]
  public void AStageInTheMiddleOfALine_GetsNoHint()
  {
    Assert.Equal([(1, 32, "[string]")], HintsIn("\"a\"\n  >> string >> std.strings.chars"));
  }

  [Fact]
  public void AStageOfUnknownType_GetsNoHint()
  {
    Assert.Empty(HintsIn("x\n  >> foo\n  >> bar"));
  }

  [Fact]
  public void APipeInsideAForBody_GetsItsHints()
  {
    const string text = "[\"1\"] >> for line {\n  line\n    >> int\n}";

    Assert.Equal([(2, 10, "int")], HintsIn(text));
  }

  [Fact]
  public void OnlyHintsInTheRequestedLines_AreSent()
  {
    const string text = "\"a\"\n  >> string\n  >> std.strings.chars\n  >> std.lists.sort";

    Assert.Equal([(2, 22, "[string]")], HintsIn(text, startLine: 2, endLine: 2));
  }

  [Theory]
  [InlineData("")]
  [InlineData(""","params":{}""")]
  [InlineData(""","params":{"textDocument":{"uri":"file:///home/fors/test.fors"}}""")]
  public void ABrokenInlayHintRequest_IsAnsweredWithNull(string parameters)
  {
    var request = $$"""{"jsonrpc":"2.0","id":12,"method":"textDocument/inlayHint"{{parameters}}}""";

    Assert.Equal(JsonValueKind.Null, ResultOf(Run(Initialize, DidOpen("1"), request), 12).ValueKind);
  }

  [Fact]
  public void InlayHintsForADocumentNotOpened_AreNull()
  {
    var session = Run(Initialize, InlayHintRequest(uri: "file:///home/fors/other.fors"));

    Assert.Equal(JsonValueKind.Null, ResultOf(session, 12).ValueKind);
    Assert.Contains("inlayHint: file:///home/fors/other.fors not opened", session.Log);
  }

  // Document symbols: the outline of a file's top-level names.

  private static string DocumentSymbolRequest(string uri = Uri) =>
    """{"jsonrpc":"2.0","id":13,"method":"textDocument/documentSymbol","params":{"textDocument":{"uri":""" +
    Json(uri) + "}}}";

  private static JsonElement DocumentSymbolsIn(string text) =>
    ResultOf(Run(Initialize, DidOpen(text), DocumentSymbolRequest()), 13);

  private static (int, int, int, int) RangeOf(JsonElement range) =>
  (
    range.GetProperty("start").GetProperty("line").GetInt32(),
    range.GetProperty("start").GetProperty("character").GetInt32(),
    range.GetProperty("end").GetProperty("line").GetInt32(),
    range.GetProperty("end").GetProperty("character").GetInt32()
  );

  [Fact]
  public void Initialize_AdvertisesDocumentSymbols()
  {
    var capabilities = Single(Initialize).GetProperty("result").GetProperty("capabilities");

    Assert.True(capabilities.GetProperty("documentSymbolProvider").GetBoolean());
  }

  [Fact]
  public void DocumentSymbols_HaveTheirKindsAndDetails()
  {
    const string text = "fn double(n: int): int { n * 2 }\nstruct P { x: int }\nenum E { A, B(int) }\n5 -> five";

    var symbols = DocumentSymbolsIn(text).EnumerateArray().ToArray();

    Assert.Equal(
      [("double", 12, "(n: int): int"), ("P", 23, null), ("E", 10, null), ("five", 13, "int")],
      symbols.Select(s => (
        s.GetProperty("name").GetString()!,
        s.GetProperty("kind").GetInt32(),
        s.TryGetProperty("detail", out var detail) ? detail.GetString() : null)));
    Assert.Equal([("x", 8)],
      symbols[1].GetProperty("children").EnumerateArray()
        .Select(c => (c.GetProperty("name").GetString()!, c.GetProperty("kind").GetInt32())));
    Assert.Equal([("A", 22), ("B", 22)],
      symbols[2].GetProperty("children").EnumerateArray()
        .Select(c => (c.GetProperty("name").GetString()!, c.GetProperty("kind").GetInt32())));
    Assert.Empty(symbols[0].GetProperty("children").EnumerateArray());
  }

  [Fact]
  public void ADocumentSymbol_CoversItsDeclaration_AndSelectsItsName()
  {
    var symbol = Assert.Single(DocumentSymbolsIn("fn double(n: int): int {\n  n * 2\n}").EnumerateArray());

    Assert.Equal((0, 0, 2, 1), RangeOf(symbol.GetProperty("range")));
    Assert.Equal((0, 3, 0, 9), RangeOf(symbol.GetProperty("selectionRange")));
  }

  [Theory]
  [InlineData("")]
  [InlineData(""","params":{}""")]
  public void ABrokenDocumentSymbolRequest_IsAnsweredWithNull(string parameters)
  {
    var request = $$"""{"jsonrpc":"2.0","id":13,"method":"textDocument/documentSymbol"{{parameters}}}""";

    Assert.Equal(JsonValueKind.Null, ResultOf(Run(Initialize, DidOpen("1"), request), 13).ValueKind);
  }

  [Fact]
  public void DocumentSymbolsForADocumentNotOpened_AreNull()
  {
    var session = Run(Initialize, DocumentSymbolRequest("file:///home/fors/other.fors"));

    Assert.Equal(JsonValueKind.Null, ResultOf(session, 13).ValueKind);
    Assert.Contains("documentSymbol: file:///home/fors/other.fors not opened", session.Log);
  }

  // Code lenses: "▶ Run test" above each test, for the editor's commands.

  private static string CodeLensRequest(string uri = Uri) =>
    """{"jsonrpc":"2.0","id":31,"method":"textDocument/codeLens","params":{"textDocument":{"uri":""" +
    Json(uri) + "}}}";

  private static JsonElement[] CodeLensesIn(string text) =>
    [.. ResultOf(Run(Initialize, DidOpen(text), CodeLensRequest()), 31).EnumerateArray()];

  [Fact]
  public void Initialize_AdvertisesCodeLenses()
  {
    var capabilities = Single(Initialize).GetProperty("result").GetProperty("capabilities");

    Assert.False(capabilities.GetProperty("codeLensProvider").GetProperty("resolveProvider").GetBoolean());
  }

  [Fact]
  public void ATest_GetsARunLink_AndTheFirstOfSeveralARunAllLink()
  {
    var lenses = CodeLensesIn("fn f(): int { 1 }\ntest \"one\" { f() >> assert_eq(1) }\n\ntest \"two\" { 1 }");

    Assert.Equal(
      [
        ("▶ Run all tests", "fors.runTests", (1, 0, 1, 10), new[] { Uri }),
        ("▶ Run test", "fors.runTest", (1, 0, 1, 10), new[] { Uri, "one" }),
        ("▶ Run test", "fors.runTest", (3, 0, 3, 10), new[] { Uri, "two" }),
      ],
      lenses.Select(l => (
        l.GetProperty("command").GetProperty("title").GetString(),
        l.GetProperty("command").GetProperty("command").GetString(),
        RangeOf(l.GetProperty("range")),
        l.GetProperty("command").GetProperty("arguments").EnumerateArray().Select(a => a.GetString()!).ToArray())));
  }

  [Fact]
  public void AFileWithoutTests_GetsNoLinks()
  {
    Assert.Empty(CodeLensesIn("1 -> test\ntest >> print"));
  }

  // Semantic tokens: what each name is, packed as the protocol wants.

  private static string SemanticTokensRequest(string uri = Uri) =>
    """{"jsonrpc":"2.0","id":14,"method":"textDocument/semanticTokens/full","params":{"textDocument":{"uri":""" +
    Json(uri) + "}}}";

  private static int[] SemanticTokensIn(string text) =>
  [
    .. ResultOf(Run(Initialize, DidOpen(text), SemanticTokensRequest()), 14).GetProperty("data").EnumerateArray()
      .Select(n => n.GetInt32())
  ];

  [Fact]
  public void Initialize_AdvertisesSemanticTokens_WithTheirLegend()
  {
    var provider = Single(Initialize).GetProperty("result").GetProperty("capabilities")
      .GetProperty("semanticTokensProvider");

    Assert.True(provider.GetProperty("full").GetBoolean());
    Assert.Equal(
      ["namespace", "struct", "enum", "enumMember", "parameter", "variable", "property", "function", "interface", "type"],
      provider.GetProperty("legend").GetProperty("tokenTypes").EnumerateArray().Select(t => t.GetString()));
    Assert.Equal(["declaration", "defaultLibrary", "mutable"],
      provider.GetProperty("legend").GetProperty("tokenModifiers").EnumerateArray().Select(t => t.GetString()));
  }

  // A trait is an interface, the legend's last type.
  [Fact]
  public void ATrait_IsAnInterface()
  {
    var data = SemanticTokensIn("trait Show { fn show(value: Self): string }");

    Assert.Equal([0, 6, 4, 8, 0b001], data[..5]);
  }

  // Every kind the library gives has a type in the legend, so the server
  // never meets one it can't send.
  [Fact]
  public void EveryHighlightKind_HasALegendType()
  {
    const string text = """
      use std.strings
      trait Show { fn show(value: Self): string }
      struct P { x: int }
      type Q = P
      enum E { A }
      impl Show for P { fn show(p: P): string { "{p.x}" } }
      fn f(n: int): int { n }
      0 -> mut v
      A >> print
      P(x: 1).x >> f >> print
      v >> strings.chars >> print
      P(x: 2) -> q: Q
      q >> print
      """;
    var kinds = Pipeline.Analyze(text).Highlights.Select(h => h.Kind).Distinct().ToList();

    Assert.Equal(Enum.GetValues<HighlightKind>().Length, kinds.Count);
    Assert.NotEmpty(SemanticTokensIn(text));
  }

  [Fact]
  public void SemanticTokens_ArePlacedRelativeToTheOneBefore()
  {
    // count: a mutable variable declared at 0:5; then count at 1:0 and 1:12;
    // print, a library function, at 2:9.
    const string text = "0 -> mut count\ncount + 1 => count\ncount >> print";

    Assert.Equal(
    [
      0, 9, 5, 5, 0b101,
      1, 0, 5, 5, 0b100,
      0, 13, 5, 5, 0b100,
      1, 0, 5, 5, 0b100,
      0, 9, 5, 7, 0b010,
    ], SemanticTokensIn(text));
  }

  [Fact]
  public void SemanticTokens_CountUtf16Units()
  {
    // The emoji takes two units, so x starts at character 8, not 7.
    Assert.Equal([0, 8, 1, 5, 0b001], SemanticTokensIn("\"👋\" -> x"));
  }

  [Theory]
  [InlineData("")]
  [InlineData(""","params":{}""")]
  public void ABrokenSemanticTokensRequest_IsAnsweredWithNull(string parameters)
  {
    var request = $$"""{"jsonrpc":"2.0","id":14,"method":"textDocument/semanticTokens/full"{{parameters}}}""";

    Assert.Equal(JsonValueKind.Null, ResultOf(Run(Initialize, DidOpen("1"), request), 14).ValueKind);
  }

  [Fact]
  public void SemanticTokensForADocumentNotOpened_AreNull()
  {
    var session = Run(Initialize, SemanticTokensRequest("file:///home/fors/other.fors"));

    Assert.Equal(JsonValueKind.Null, ResultOf(session, 14).ValueKind);
    Assert.Contains("semanticTokens: file:///home/fors/other.fors not opened", session.Log);
  }

  // Formatting: one edit replacing the whole document, or none.

  private static string FormattingRequest(string uri = Uri) =>
    """{"jsonrpc":"2.0","id":15,"method":"textDocument/formatting","params":{"textDocument":{"uri":""" +
    Json(uri) + """},"options":{"tabSize":4,"insertSpaces":true}}}""";

  private static JsonElement[] EditsFor(string text) =>
    [.. ResultOf(Run(Initialize, DidOpen(text), FormattingRequest()), 15).EnumerateArray()];

  [Fact]
  public void Initialize_AdvertisesFormatting()
  {
    var capabilities = Single(Initialize).GetProperty("result").GetProperty("capabilities");

    Assert.True(capabilities.GetProperty("documentFormattingProvider").GetBoolean());
  }

  [Fact]
  public void Formatting_ReplacesTheWholeDocument()
  {
    var edit = Assert.Single(EditsFor("fn f() {\n      1+2 >> print\n}"));

    Assert.Equal("fn f() {\n  1 + 2 >> print\n}\n", edit.GetProperty("newText").GetString());
    Assert.Equal((0, 0, 2, 1), RangeOf(edit.GetProperty("range")));
  }

  [Fact]
  public void Formatting_IgnoresTheEditorsTabSize()
  {
    var edit = Assert.Single(EditsFor("if true {\n1\n}"));

    Assert.Equal("if true {\n  1\n}\n", edit.GetProperty("newText").GetString());
  }

  [Theory]
  [InlineData("1 + 2 >> print\n")]
  [InlineData("1 +   )")]
  public void AFormattedDocument_OrOneWithErrors_GetsNoEdits(string text)
  {
    Assert.Empty(EditsFor(text));
  }

  [Fact]
  public void FormattingADocumentNotOpened_IsNull()
  {
    var session = Run(Initialize, FormattingRequest("file:///home/fors/other.fors"));

    Assert.Equal(JsonValueKind.Null, ResultOf(session, 15).ValueKind);
  }

  // A standard library file, opened through go-to-definition or edited, is
  // checked as one: its natives are no errors, its parse errors still are.

  private static string StdUri(string file) =>
    Fors.LanguageServer.Lsp.DiagnosticsMapper.FileUri(Path.Combine(Pipeline.StandardLibraryFolder, file));

  [Fact]
  public void AStdFile_HasNoErrorsForItsNatives()
  {
    var text = File.ReadAllText(Path.Combine(Pipeline.StandardLibraryFolder, "prelude.fors"));

    var published = Assert.Single(Published(Run(Initialize, DidOpen(text, StdUri("prelude.fors")))));

    Assert.Empty(Diagnostics(published));
  }

  [Fact]
  public void AStdFile_StillGetsItsOtherErrors()
  {
    var diagnostic = SingleDiagnostic(Initialize, DidOpen("native fn f(a: strng): int", StdUri("prelude.fors")));

    Assert.Equal("unknown type 'strng' (did you mean 'string'?)", Message(diagnostic));
  }

  [Fact]
  public void TheSameNativesInAnotherFile_AreErrors()
  {
    var diagnostic = SingleDiagnostic(Initialize, DidOpen("native fn f(a: int): int"));

    Assert.Equal("native functions can only be declared in the standard library", Message(diagnostic));
  }

  [Theory]
  [InlineData("untitled:Untitled-1")]
  [InlineData("not a uri")]
  public void ADocumentThatIsNoFile_IsAProgram(string uri)
  {
    var diagnostic = SingleDiagnostic(Initialize, DidOpen("native fn f(a: int): int", uri));

    Assert.Equal("native functions can only be declared in the standard library", Message(diagnostic));
  }

  // The document store: didOpen, didChange and didClose keep the text of
  // each open file, and every open or change publishes that file's
  // diagnostics as a notification. Closing a file publishes an empty list.

  private const string Uri = "file:///home/fors/test.fors";

  private static string Json(string text) => JsonSerializer.Serialize(text);

  private static string Notify(string method, string parameters) =>
    $$"""{"jsonrpc":"2.0","method":"{{method}}","params":{{parameters}}}""";

  private static string DidOpen(string text, string uri = Uri) =>
    Notify("textDocument/didOpen",
      $$$"""{"textDocument":{"uri":{{{Json(uri)}}},"languageId":"fors","version":1,"text":{{{Json(text)}}}}}""");

  private static string DidChange(string text, string uri = Uri) => DidChangeAll([text], uri);

  private static string DidChangeAll(string[] texts, string uri = Uri) =>
    Notify("textDocument/didChange",
      $$"""{"textDocument":{"uri":{{Json(uri)}},"version":2},"contentChanges":[{{string.Join(",", texts.Select(t => $$"""{"text":{{Json(t)}}}"""))}}]}""");

  private static string DidClose(string uri = Uri) =>
    Notify("textDocument/didClose", $$$"""{"textDocument":{"uri":{{{Json(uri)}}}}}""");

  // The params of every publishDiagnostics the server sent, in order.
  private static JsonElement[] Published(Session session) =>
  [
    .. session.Responses
      .Where(r => r.TryGetProperty("method", out var method) &&
                  method.GetString() == "textDocument/publishDiagnostics")
      .Select(r => r.GetProperty("params"))
  ];

  private static JsonElement[] Diagnostics(JsonElement published) =>
    [.. published.GetProperty("diagnostics").EnumerateArray()];

  // The only diagnostic of the only publish in a session.
  private static JsonElement SingleDiagnostic(params string[] messages) =>
    Assert.Single(Diagnostics(Assert.Single(Published(Run(messages)))));

  private static (int, int, int, int) Range(JsonElement diagnostic)
  {
    var range = diagnostic.GetProperty("range");
    var start = range.GetProperty("start");
    var end = range.GetProperty("end");
    return (start.GetProperty("line").GetInt32(), start.GetProperty("character").GetInt32(),
      end.GetProperty("line").GetInt32(), end.GetProperty("character").GetInt32());
  }

  private static string Message(JsonElement diagnostic) => diagnostic.GetProperty("message").GetString()!;

  [Fact]
  public void DidOpen_PublishesTheErrors()
  {
    var diagnostic = SingleDiagnostic(Initialize, DidOpen("1 + )"));

    Assert.Contains("expected an expression", Message(diagnostic));
    Assert.Equal((0, 4, 0, 5), Range(diagnostic));
    Assert.Equal(1, diagnostic.GetProperty("severity").GetInt32());
    Assert.Equal("fors", diagnostic.GetProperty("source").GetString());
  }

  // Warnings are published with the errors: an unused name as a warning
  // tagged unnecessary, so the editor fades it; a todo as a plain warning.
  [Fact]
  public void AnUnusedName_IsAFadedWarning()
  {
    var diagnostic = SingleDiagnostic(Initialize, DidOpen("1 -> count"));
    var tags = diagnostic.GetProperty("tags").EnumerateArray().Select(t => t.GetInt32());

    Assert.Equal(2, diagnostic.GetProperty("severity").GetInt32());
    Assert.Equal([1], tags);
    Assert.Equal((0, 5, 0, 10), Range(diagnostic));
  }

  [Fact]
  public void ATodo_IsAWarningWithoutTags()
  {
    var diagnostic = SingleDiagnostic(Initialize, DidOpen("fn _f(): int { \"later\" >> todo }"));

    Assert.Equal(2, diagnostic.GetProperty("severity").GetInt32());
    Assert.False(diagnostic.TryGetProperty("tags", out _));
    Assert.Equal("not implemented yet: later", Message(diagnostic));
  }

  // A project file is checked as one, not compiled as a program.
  [Fact]
  public void AProjectFile_IsCheckedAsOne()
  {
    const string uri = "file:///home/fors/aoc/fors.project";
    var diagnostic = SingleDiagnostic(Initialize, DidOpen("Project(nam: \"x\", name: \"y\")", uri));

    Assert.Equal("Project has no field 'nam' (did you mean 'name'?)", Message(diagnostic));
  }

  [Fact]
  public void AGoodProjectFile_HasNoErrors()
  {
    var session = Run(Initialize, DidOpen("Project(name: \"aoc\")", "file:///home/fors/aoc/fors.project"));

    Assert.Empty(Diagnostics(Assert.Single(Published(session))));
  }

  // A hint goes into the squiggle's text, notes onto lines of their own,
  // and other places into related information in the same document.
  [Fact]
  public void AHint_IsPartOfTheMessage()
  {
    var diagnostic = SingleDiagnostic(Initialize, DidOpen("\"a\" >> lines"));

    Assert.Equal("'lines' is not defined (did you mean 'std.strings.lines'?)", Message(diagnostic));
    Assert.False(diagnostic.TryGetProperty("relatedInformation", out _));
  }

  [Fact]
  public void RelatedPlacesAndNotes_AreSent()
  {
    var diagnostic = SingleDiagnostic(Initialize, DidOpen("0 -> count\ncount + 1 => count"));
    var related = Assert.Single(diagnostic.GetProperty("relatedInformation").EnumerateArray());
    var location = related.GetProperty("location");

    Assert.Equal("'count' is not mutable\nnote: bind it with '-> mut count' to change it", Message(diagnostic));
    Assert.Equal("'count' is bound here", related.GetProperty("message").GetString());
    Assert.Equal(Uri, location.GetProperty("uri").GetString());
    Assert.Equal((0, 5, 0, 10), Range(location));
  }

  [Fact]
  public void PublishDiagnostics_IsANotificationForTheDocument()
  {
    var session = Run(Initialize, DidOpen("1 +"));
    var notification = session.Responses[1];

    Assert.Equal("2.0", notification.GetProperty("jsonrpc").GetString());
    Assert.Equal("textDocument/publishDiagnostics", notification.GetProperty("method").GetString());
    Assert.False(notification.TryGetProperty("id", out _), "a notification has no id");
    Assert.Equal(Uri, notification.GetProperty("params").GetProperty("uri").GetString());
  }

  [Theory]
  [InlineData("")]
  [InlineData("1 + 2 >> print")]
  [InlineData("fn double(n: int): int { n * 2 }\n4 >> double >> print")]
  public void DidOpenWithoutErrors_PublishesAnEmptyList(string text)
  {
    var published = Assert.Single(Published(Run(Initialize, DidOpen(text))));

    Assert.Empty(Diagnostics(published));
  }

  // Nothing runs, so a program that would fail at runtime is clean.
  [Theory]
  [InlineData("1 / 0")]
  [InlineData("\"abc\" >> int")]
  [InlineData("[1] >> get(5)")]
  public void RuntimeErrors_AreNotPublished(string text)
  {
    Assert.Empty(Diagnostics(Assert.Single(Published(Run(Initialize, DidOpen(text))))));
  }

  // Compile errors are published too, once the file parses.
  [Theory]
  [InlineData("x >> print", "'x' is not defined", 0, 0, 0, 1)]
  [InlineData("1 -> x\n2 => x\nx >> print", "'x' is not mutable", 1, 0, 1, 6)]
  public void CompileErrors_ArePublished(string text, string message, int startLine, int startCharacter,
    int endLine, int endCharacter)
  {
    var diagnostic = SingleDiagnostic(Initialize, DidOpen(text));

    Assert.Contains(message, Message(diagnostic));
    Assert.Equal((startLine, startCharacter, endLine, endCharacter), Range(diagnostic));
  }

  // Fors counts lines and columns from 1, LSP from 0.
  [Theory]
  [InlineData("1 + )", 0, 4)]
  [InlineData("1\n2\n3 + )", 2, 4)]
  [InlineData("1\r\n2\r\n3 + )", 2, 4)]
  [InlineData("    1 + )", 0, 8)]
  public void Positions_CountFromZero(string text, int line, int character)
  {
    var diagnostic = SingleDiagnostic(Initialize, DidOpen(text));

    Assert.Equal((line, character, line, character + 1), Range(diagnostic));
  }

  // LSP characters are UTF-16 code units, which are C# chars: an emoji
  // takes two, an é one.
  [Theory]
  [InlineData("\"👋\" + )", 7)]
  [InlineData("\"é\" + )", 6)]
  [InlineData("\"日本\" + )", 7)]
  public void Characters_AreCountedInUtf16Units(string text, int character)
  {
    var diagnostic = SingleDiagnostic(Initialize, DidOpen(text));

    Assert.Equal((0, character, 0, character + 1), Range(diagnostic));
  }

  // Something missing at the end of the file is an empty range right after
  // the last token, on its line.
  [Theory]
  [InlineData("1 +\n", 0, 3)]
  [InlineData("[] >>\n\n# a comment\n", 0, 5)]
  [InlineData("x\n[] >>", 1, 5)]
  public void MissingAtTheEnd_IsAnEmptyRangeAfterTheLastToken(string text, int line, int character)
  {
    var diagnostic = SingleDiagnostic(Initialize, DidOpen(text));

    Assert.Equal((line, character, line, character), Range(diagnostic));
  }

  [Fact]
  public void SeveralErrors_AreAllPublishedInOrder()
  {
    var published = Assert.Single(Published(Run(Initialize, DidOpen("1 + )\n2\n3 * )"))));

    Assert.Equal([(0, 4, 0, 5), (2, 4, 2, 5)], Diagnostics(published).Select(Range));
  }

  [Fact]
  public void DidChange_PublishesForTheNewText()
  {
    var published = Published(Run(Initialize, DidOpen("1 + 2"), DidChange("1 + )"), DidChange("1 + 3")));

    Assert.Equal(3, published.Length);
    Assert.Empty(Diagnostics(published[0]));
    Assert.Contains("expected an expression", Message(Assert.Single(Diagnostics(published[1]))));
    Assert.Empty(Diagnostics(published[2]));
  }

  // Under full sync each change holds the whole text, so the last one is
  // the document.
  [Theory]
  [InlineData(new[] { "1 + )", "1 + 2" }, 0)]
  [InlineData(new[] { "1 + 2", "1 + )" }, 1)]
  [InlineData(new[] { "1 + )", "x", "1 + 2 + )" }, 1)]
  public void SeveralChanges_TheLastOneWins(string[] texts, int errors)
  {
    var published = Published(Run(Initialize, DidOpen("1"), DidChangeAll(texts)));

    Assert.Equal(2, published.Length);
    Assert.Equal(errors, Diagnostics(published[1]).Length);
  }

  [Fact]
  public void DidClose_PublishesAnEmptyList()
  {
    var published = Published(Run(Initialize, DidOpen("1 + )"), DidClose()));

    Assert.Equal(2, published.Length);
    Assert.Single(Diagnostics(published[0]));
    Assert.Equal(Uri, published[1].GetProperty("uri").GetString());
    Assert.Empty(Diagnostics(published[1]));
  }

  [Fact]
  public void ADocumentNotOpen_IsIgnoredByChangeAndClose()
  {
    var session = Run(Initialize, DidChange("1 + )"), DidClose());

    Assert.Empty(Published(session));
    Assert.Contains("not opened", session.Log);
  }

  [Fact]
  public void AChangeAfterClose_IsIgnored()
  {
    var published = Published(Run(Initialize, DidOpen("1"), DidClose(), DidChange("1 + )")));

    Assert.Equal(2, published.Length);
    Assert.All(published, p => Assert.Empty(Diagnostics(p)));
  }

  [Fact]
  public void AClosedDocument_CanBeOpenedAgain()
  {
    var published = Published(Run(Initialize, DidOpen("1"), DidClose(), DidOpen("1 + )"), DidChange("2 + )")));

    Assert.Equal(4, published.Length);
    Assert.Single(Diagnostics(published[3]));
  }

  // Each document is published under its own URI, and changing or closing
  // one never publishes the other.
  [Fact]
  public void Documents_AreKeptApart()
  {
    const string other = "file:///home/fors/other.fors";

    var published = Published(Run(
      Initialize,
      DidOpen("1 + )", Uri),
      DidOpen("2", other),
      DidChange("3 + )", other),
      DidClose(Uri),
      DidChange("4", other)));

    Assert.Equal([Uri, other, other, Uri, other], published.Select(p => p.GetProperty("uri").GetString()));
    Assert.Equal([1, 0, 1, 0, 0], published.Select(p => Diagnostics(p).Length));
  }

  // The URI is never parsed: it goes back exactly as the client sent it.
  [Theory]
  [InlineData("untitled:Untitled-1")]
  [InlineData("file:///c%3A/Users/S%C3%A9bastian/day%201.fors")]
  [InlineData("not a uri at all")]
  public void TheUri_ComesBackUnchanged(string uri)
  {
    var published = Assert.Single(Published(Run(Initialize, DidOpen("1", uri))));

    Assert.Equal(uri, published.GetProperty("uri").GetString());
  }

  [Fact]
  public void DocumentNotificationsBeforeInitialize_AreDropped()
  {
    var session = Run(DidOpen("1 + )"), DidChange("1 + )"), DidClose(), Initialize);

    Assert.Empty(Published(session));
    Assert.Equal(["1"], session.Responses.Select(r => r.GetProperty("id").ToString()));
    Assert.Contains("not initialized", session.Log);
  }

  // A document opened before initialize was dropped, so changing it
  // afterwards changes nothing.
  [Fact]
  public void ADocumentOpenedBeforeInitialize_IsNotKept()
  {
    Assert.Empty(Published(Run(DidOpen("1"), Initialize, DidChange("1 + )"))));
  }

  // Broken params are logged and otherwise ignored: a notification can't be
  // answered, and the server keeps going.
  [Theory]
  [InlineData("textDocument/didOpen", "{}")]
  [InlineData("textDocument/didOpen", "null")]
  [InlineData("textDocument/didOpen", """{"textDocument":null}""")]
  [InlineData("textDocument/didOpen", """{"textDocument":{}}""")]
  [InlineData("textDocument/didOpen", """{"textDocument":{"uri":"file:///x.fors"}}""")]
  [InlineData("textDocument/didOpen", """{"textDocument":{"text":"1"}}""")]
  [InlineData("textDocument/didOpen", """{"textDocument":5}""")]
  [InlineData("textDocument/didOpen", """{"textDocument":{"uri":"file:///x.fors","version":"1","text":"1"}}""")]
  [InlineData("textDocument/didChange", """{"textDocument":{"uri":"file:///x.fors"},"contentChanges":[]}""")]
  [InlineData("textDocument/didChange", """{"textDocument":{"uri":"file:///x.fors"},"contentChanges":[{}]}""")]
  [InlineData("textDocument/didChange", """{"textDocument":{"uri":"file:///x.fors"},"contentChanges":[null]}""")]
  [InlineData("textDocument/didChange", """{"textDocument":{"uri":"file:///x.fors"}}""")]
  [InlineData("textDocument/didChange", """{"contentChanges":[{"text":"1"}]}""")]
  [InlineData("textDocument/didChange", """{"textDocument":{"uri":"file:///x.fors"},"contentChanges":[{"text":5}]}""")]
  [InlineData("textDocument/didClose", "{}")]
  [InlineData("textDocument/didClose", """{"textDocument":{}}""")]
  [InlineData("textDocument/didClose", """{"textDocument":"file:///x.fors"}""")]
  public void BrokenParams_AreLoggedAndIgnored(string method, string parameters)
  {
    var session = Run(Initialize, Notify(method, parameters), Shutdown, Exit);

    Assert.Empty(Published(session));
    Assert.Equal(["1", "2"], session.Responses.Select(r => r.GetProperty("id").ToString()));
    Assert.Equal(0, session.ExitCode);
    Assert.Contains(method.Split('/')[1], session.Log);
  }

  // A broken change leaves the document as it was, so it can still be
  // closed and is still known to later changes.
  [Fact]
  public void ABrokenChange_KeepsTheDocument()
  {
    var published = Published(Run(
      Initialize,
      DidOpen("1"),
      Notify("textDocument/didChange", $$"""{"textDocument":{"uri":"{{Uri}}"},"contentChanges":[]}"""),
      DidChange("1 + )")));

    Assert.Equal(2, published.Length);
    Assert.Single(Diagnostics(published[1]));
  }

  [Fact]
  public void MissingParams_AreLoggedAndIgnored()
  {
    var session = Run(Initialize, """{"jsonrpc":"2.0","method":"textDocument/didOpen"}""", Shutdown);

    Assert.Empty(Published(session));
    Assert.Equal(2, session.Responses.Length);
    Assert.Contains("didOpen", session.Log);
  }

  // Completion: a request, so it is always answered, with an empty list when
  // nothing fits. The text before the cursor decides: after a path with a
  // dot it offers what the path holds, otherwise everything visible without
  // a path.

  // After a tuple's name and a dot: its items by their places, with their types.
  [Theory]
  [InlineData("(1, \"a\") -> pair\npair.", 1, 5, new[] { "0: int", "1: string" })]
  [InlineData("(1, (true, [\"a\"])) -> p\np.1.", 1, 4, new[] { "0: bool", "1: [string]" })]
  [InlineData("struct S { t: (int, int) }\nS(t: (1, 2)) -> s\ns.t.", 2, 4, new[] { "0: int", "1: int" })]
  [InlineData("fn f(pair: (int, fn(int): int)) {\n  pair.\n}", 1, 7, new[] { "0: int", "1: fn(int): int" })]
  public void CompletionAfterATuple_OffersItsItems(string text, int line, int character, string[] details)
  {
    var items = CompletionsIn(Run(Initialize, DidOpen(text), CompletionRequest(line, character)));

    Assert.Equal(details, items.Select(i => i.GetProperty("detail").GetString()));
    Assert.Equal(Enumerable.Range(0, details.Length).Select(i => $"{i}"), items.Select(i => i.GetProperty("label").GetString()));
  }

  private static string CompletionRequest(int line, int character, string uri = Uri) =>
    $$$$"""{"jsonrpc":"2.0","id":9,"method":"textDocument/completion","params":{"textDocument":{"uri":{{{{Json(uri)}}}}},"position":{"line":{{{{line}}}},"character":{{{{character}}}}}}}""";

  private static JsonElement[] CompletionsIn(Session session) =>
  [
    .. session.Responses
      .Single(r => r.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.GetInt32() == 9)
      .GetProperty("result").EnumerateArray()
  ];

  private static JsonElement[] Complete(string text, int line, int character) =>
    CompletionsIn(Run(Initialize, DidOpen(text), CompletionRequest(line, character)));

  // An item for a name of a module the file doesn't use yet, which shows
  // the module it comes from.
  private static bool IsImport(JsonElement item) => item.TryGetProperty("labelDetails", out _);

  // The labels of the completions at the end of a one-line text, leaving
  // out names to import.
  private static string[] LabelsAfter(string text) =>
    [.. Complete(text, 0, text.Length).Where(i => !IsImport(i)).Select(i => i.GetProperty("label").GetString()!)
      .Order(StringComparer.Ordinal)];

  private static int KindOf(JsonElement[] items, string label) =>
    items.Single(i => i.GetProperty("label").GetString() == label).GetProperty("kind").GetInt32();

  private const int FunctionKind = 3;
  private const int ModuleKind = 9;
  private const int KeywordKind = 14;

  private static readonly string[] StdModules = ["binary", "bits", "crypto", "env", "floats", "http", "io", "js", "json", "lists", "log", "maps", "math", "net", "panics", "paths", "project", "reflect", "regex", "results", "seqs", "sets", "sqlite", "strings", "tasks", "time"];

  [Fact]
  public void Initialize_AdvertisesCompletionAfterADotAndASpace()
  {
    var provider = Single(Initialize).GetProperty("result").GetProperty("capabilities").GetProperty("completionProvider");

    Assert.Equal([".", " "], provider.GetProperty("triggerCharacters").EnumerateArray().Select(t => t.GetString()));
  }

  [Fact]
  public void Completion_WithoutADot_OffersWhatIsVisibleEverywhere()
  {
    var items = Complete("", 0, 0);

    Assert.Equal(ModuleKind, KindOf(items, "std"));
    Assert.Equal(FunctionKind, KindOf(items, "print"));
    Assert.Equal(FunctionKind, KindOf(items, "get_or"));
    Assert.Equal(FunctionKind, KindOf(items, "remove"));
    Assert.Equal(KeywordKind, KindOf(items, "fn"));
    Assert.Equal(KeywordKind, KindOf(items, "while"));
    Assert.Equal(KeywordKind, KindOf(items, "use"));
  }

  // Module natives need a path or a use, so offering them bare would give
  // "not defined".
  [Theory]
  [InlineData("lines")]
  [InlineData("split")]
  [InlineData("keys")]
  [InlineData("sort")]
  [InlineData("abs")]
  [InlineData("read")]
  public void Completion_WithoutADot_OffersModuleNativesToImport(string name)
  {
    Assert.DoesNotContain(LabelsAfter(""), label => label == name);
    Assert.Contains(Complete("", 0, 0), i => IsImport(i) && i.GetProperty("label").GetString() == name);
  }

  [Theory]
  [InlineData("std.")]
  [InlineData("x >> std.")]
  [InlineData("use std.")]
  [InlineData("    std.")]
  [InlineData("f(std.")]
  [InlineData("[std.")]
  public void CompletionAfterStd_OffersTheModules(string text)
  {
    var items = Complete(text, 0, text.Length);

    Assert.Equal(StdModules, items.Select(i => i.GetProperty("label").GetString()).Order(StringComparer.Ordinal));
    Assert.All(items, i => Assert.Equal(ModuleKind, i.GetProperty("kind").GetInt32()));
  }

  // std.time is a namespace of modules written only in Fors, which have no
  // built-ins, so they come from the modules' list.
  [Theory]
  [InlineData("std.time.")]
  [InlineData("use std.time.")]
  [InlineData("x >> std.time.")]
  public void CompletionAfterANamespace_OffersItsModules(string text)
  {
    var items = Complete(text, 0, text.Length);

    Assert.Equal(["date_times", "dates", "durations", "times", "timestamps", "zones"],
      items.Select(i => i.GetProperty("label").GetString()).Order(StringComparer.Ordinal));
    Assert.All(items, i => Assert.Equal(ModuleKind, i.GetProperty("kind").GetInt32()));
  }

  // A standard module written in Fors offers its pub names after its full
  // path, in code and in a `use` being typed, and after the name a `use`
  // gives it; its private helpers never.
  [Theory]
  [InlineData("use std.time.dates.")]
  [InlineData("std.time.dates.")]
  [InlineData("x >> std.time.dates.")]
  [InlineData("use std.time.dates\ndates.")]
  [InlineData("use std.time.dates -> d\nd.")]
  public void CompletionAfterATimeModule_OffersItsNames(string text)
  {
    var labels = LabelsAtEnd(text);

    Assert.Contains("Date", labels);
    Assert.Contains("add_months", labels);
    Assert.Contains("Monday", labels);
    Assert.DoesNotContain("floor_div", labels);
  }

  [Fact]
  public void CompletionInAListAfterANamespace_OffersItsModules()
  {
    Assert.Equal(["date_times", "dates", "durations", "times", "timestamps", "zones"], LabelsAfter("use std.time.{"));
    Assert.Contains("dates", LabelsAfter("use std.time.{times, "));
  }

  [Fact]
  public void CompletionInAListAfterATimeModule_OffersItsNames()
  {
    var labels = LabelsAfter("use std.time.dates.{");

    Assert.Contains("Date", labels);
    Assert.Contains("add_months", labels);
    Assert.DoesNotContain("floor_div", labels);
  }

  [Fact]
  public void HoverOnAModuleInAListAfterANamespace_ShowsTheModule()
  {
    Assert.StartsWith("```fors\nmodule std.time.dates\n```", HoverMarkdown(HoverAt("use std.time.{da^tes}")));
  }

  [Fact]
  public void CompletionAfterAModuleFromANamespaceList_OffersItsNames()
  {
    Assert.Contains("add_months", LabelsAtEnd("use std.time.{dates}\ndates."));
  }

  [Fact]
  public void ATimeModulesFunction_ComesWithItsSignatureAndDocumentation()
  {
    var item = CompleteAtEnd("std.time.timestamps.").Single(i => i.GetProperty("label").GetString() == "now");

    Assert.Equal("fn now(): Timestamp", item.GetProperty("detail").GetString());
    Assert.Equal("The current moment.", item.GetProperty("documentation").GetProperty("value").GetString());
  }

  [Theory]
  [InlineData("std.strings.", new[] { "chars", "code", "contains", "count", "ends_with", "from_code", "index_of", "ints", "is_digit", "is_letter", "is_space", "join", "lines", "lower", "pad_left", "pad_right", "repeat", "replace", "reverse", "split", "split_once", "starts_with", "trim", "trim_end", "trim_start", "upper", "words" })]
  [InlineData("std.maps.", new[] { "entries", "filter", "from_entries", "keys", "map_values", "merge", "pop", "update", "values" })]
  [InlineData("std.io.console.", new[] { "eprint", "read_all", "read_line" })]
  [InlineData("std.math.", new[] { "abs", "clamp", "gcd", "lcm", "max", "min", "mod", "parse_base", "pow", "sign", "sum_range", "to_base" })]
  [InlineData("std.lists.", new[] { "all", "any", "chunks", "count", "drop", "drop_while", "enumerate", "filter", "find", "first", "flat_map", "flatten", "fold", "frequencies", "group_by", "index_of", "insert", "map", "max", "max_by", "min", "min_by", "partition", "product", "repeat", "reverse", "sort", "sort_by", "sum", "take", "take_while", "transpose", "unique", "unzip", "windows", "zip" })]
  [InlineData("x >> std.strings.", new[] { "chars", "code", "contains", "count", "ends_with", "from_code", "index_of", "ints", "is_digit", "is_letter", "is_space", "join", "lines", "lower", "pad_left", "pad_right", "repeat", "replace", "reverse", "split", "split_once", "starts_with", "trim", "trim_end", "trim_start", "upper", "words" })]
  [InlineData("use std.maps.", new[] { "entries", "filter", "from_entries", "keys", "map_values", "merge", "pop", "update", "values" })]
  public void CompletionAfterAModule_OffersItsMembers(string text, string[] expected)
  {
    var items = Complete(text, 0, text.Length);

    Assert.Equal(expected, items.Select(i => i.GetProperty("label").GetString()).Order(StringComparer.Ordinal));
    Assert.All(items, i => Assert.Equal(FunctionKind, i.GetProperty("kind").GetInt32()));
  }

  // What is typed after the dot doesn't narrow the answer: the editor filters.
  [Theory]
  [InlineData("std.strings.sp", "std.strings.")]
  [InlineData("std.st", "std.")]
  public void APartialWord_GivesTheSameList(string text, string without)
  {
    Assert.Equal(LabelsAfter(without), LabelsAfter(text));
  }

  // A dot that isn't a known path gives no popup at all: no keywords while
  // typing a range.
  [Theory]
  [InlineData("1..")]
  [InlineData("x.")]
  [InlineData("std.nope.")]
  [InlineData("std.strings.split.")]
  public void AnUnknownPath_OffersNothing(string text)
  {
    Assert.Empty(Complete(text, 0, text.Length));
  }

  // A plain word without a dot is the start of a name: everything is offered
  // and the editor filters.
  [Theory]
  [InlineData("pri")]
  [InlineData("x >> pri")]
  [InlineData("x >> ")]
  [InlineData("1..=")]
  public void AWordWithoutADot_OffersTheGeneralList(string text)
  {
    Assert.Contains("print", LabelsAfter(text));
    Assert.Contains("std", LabelsAfter(text));
  }

  // Only the text before the cursor counts, on the cursor's own line.
  [Theory]
  [InlineData("std.strings.x", 0, 4)]
  [InlineData("std.\nprint", 0, 4)]
  [InlineData("1\n2\nstd.", 2, 4)]
  [InlineData("1\r\n2\r\nstd.", 2, 4)]
  [InlineData("1\r\nstd.\r\n3", 1, 4)]
  public void TheCursorsPosition_Decides(string text, int line, int character)
  {
    Assert.Equal(StdModules, Complete(text, line, character).Select(i => i.GetProperty("label").GetString())
      .Order(StringComparer.Ordinal));
  }

  // The same text with the cursor earlier on the line is no path at all.
  [Fact]
  public void TextAfterTheCursor_DoesNotCount()
  {
    Assert.Contains(Complete("x >> std.strings.", 0, 5), i => i.GetProperty("label").GetString() == "print");
  }

  // LSP characters are UTF-16 units: an emoji before the cursor counts two.
  [Fact]
  public void TheCharacter_CountsUtf16Units()
  {
    const string text = "\"👋\" >> std.";

    Assert.Equal(StdModules, Complete(text, 0, text.Length).Select(i => i.GetProperty("label").GetString())
      .Order(StringComparer.Ordinal));
  }

  // A position beyond the text can happen for a moment, when the editor and
  // the server are out of step; it must not throw.
  [Theory]
  [InlineData("std.", 0, 99, ModuleKind, "io")]
  [InlineData("std.\nx", 0, 99, ModuleKind, "io")]
  [InlineData("std.", 5, 0, ModuleKind, "std")]
  [InlineData("", 0, 3, ModuleKind, "std")]
  public void APositionBeyondTheText_IsClamped(string text, int line, int character, int kind, string label)
  {
    Assert.Equal(kind, KindOf(Complete(text, line, character), label));
  }

  // The answer follows the document as it changes, and stops when it closes.
  [Fact]
  public void Completion_ReadsTheCurrentText()
  {
    var items = CompletionsIn(Run(Initialize, DidOpen("x"), DidChange("std."), CompletionRequest(0, 4)));

    Assert.Equal(ModuleKind, KindOf(items, "io"));
  }

  [Fact]
  public void CompletionInAClosedDocument_IsAnEmptyList()
  {
    Assert.Empty(CompletionsIn(Run(Initialize, DidOpen("std."), DidClose(), CompletionRequest(0, 4))));
  }

  [Fact]
  public void CompletionInAnUnknownDocument_IsAnEmptyList()
  {
    var session = Run(Initialize, DidOpen("std."), CompletionRequest(0, 4, "file:///other.fors"));

    Assert.Empty(CompletionsIn(session));
    Assert.Contains("not opened", session.Log);
  }

  // A request is always answered, so broken params get an empty list, with
  // the request's id, and the server goes on.
  [Theory]
  [InlineData("{}")]
  [InlineData("null")]
  [InlineData("""{"textDocument":{"uri":"file:///x.fors"}}""")]
  [InlineData("""{"position":{"line":0,"character":0}}""")]
  [InlineData("""{"textDocument":{},"position":{"line":0,"character":0}}""")]
  [InlineData("""{"textDocument":5,"position":{"line":0,"character":0}}""")]
  [InlineData("""{"textDocument":{"uri":"file:///x.fors"},"position":"here"}""")]
  public void BrokenCompletionParams_GetAnEmptyList(string parameters)
  {
    var session = Run(
      Initialize,
      $$$"""{"jsonrpc":"2.0","id":9,"method":"textDocument/completion","params":{{{parameters}}}}""",
      Shutdown,
      Exit);

    Assert.Empty(CompletionsIn(session));
    Assert.Equal(0, session.ExitCode);
  }

  [Fact]
  public void MissingCompletionParams_GetAnEmptyList()
  {
    var session = Run(Initialize, """{"jsonrpc":"2.0","id":9,"method":"textDocument/completion"}""");

    Assert.Empty(CompletionsIn(session));
  }

  [Fact]
  public void CompletionBeforeInitialize_IsRefused()
  {
    Assert.Equal(-32002, ErrorCode(Single(CompletionRequest(0, 0))));
  }

  // Completion from the file's own use declarations, functions and binds.

  private static string[] LabelsAtEnd(string text)
  {
    var lines = text.Split('\n');
    return [.. Complete(text, lines.Length - 1, lines[^1].Length).Where(i => !IsImport(i))
      .Select(i => i.GetProperty("label").GetString()!).Order(StringComparer.Ordinal)];
  }

  private static JsonElement[] CompleteAtEnd(string text)
  {
    var lines = text.Split('\n');
    return Complete(text, lines.Length - 1, lines[^1].Length);
  }

  private static bool Offers(string text, string label) => LabelsAtEnd(text).Contains(label);

  private const int VariableKind = 6;

  [Theory]
  [InlineData("use std.math\nmath.", new[] { "abs", "clamp", "gcd", "lcm", "max", "min", "mod", "parse_base", "pow", "sign", "sum_range", "to_base" })]
  [InlineData("use std.math\n-235 >> math.", new[] { "abs", "clamp", "gcd", "lcm", "max", "min", "mod", "parse_base", "pow", "sign", "sum_range", "to_base" })]
  [InlineData("use std.maps -> m\nm.", new[] { "entries", "filter", "from_entries", "keys", "map_values", "merge", "pop", "update", "values" })]
  [InlineData("use std.strings -> str\n\"a\" >> str.", new[] { "chars", "code", "contains", "count", "ends_with", "from_code", "index_of", "ints", "is_digit", "is_letter", "is_space", "join", "lines", "lower", "pad_left", "pad_right", "repeat", "replace", "reverse", "split", "split_once", "starts_with", "trim", "trim_end", "trim_start", "upper", "words" })]
  [InlineData("use std.strings -> str\n\"a\" >> str.sp", new[] { "chars", "code", "contains", "count", "ends_with", "from_code", "index_of", "ints", "is_digit", "is_letter", "is_space", "join", "lines", "lower", "pad_left", "pad_right", "repeat", "replace", "reverse", "split", "split_once", "starts_with", "trim", "trim_end", "trim_start", "upper", "words" })]
  [InlineData("use std.maps -> m\nfn f(): none { [:] >> m.", new[] { "entries", "filter", "from_entries", "keys", "map_values", "merge", "pop", "update", "values" })]
  public void CompletionAfterAUsedModule_OffersItsMembers(string text, string[] expected)
  {
    Assert.Equal(expected, LabelsAtEnd(text));
  }

  // Not a module alias: a used function, a renamed module's old name, and a
  // use list, which adds names rather than a module.
  [Theory]
  [InlineData("use std.strings.split\nsplit.")]
  [InlineData("use std.strings -> str\nstrings.")]
  [InlineData("use std.strings.{trim}\nstrings.")]
  [InlineData("use std.strng\nstrng.")]
  public void CompletionAfterSomethingElse_OffersNothing(string text)
  {
    Assert.Empty(LabelsAtEnd(text));
  }

  [Theory]
  [InlineData("use std.strings.{", new[] { "chars", "code", "contains", "count", "ends_with", "from_code", "index_of", "ints", "is_digit", "is_letter", "is_space", "join", "lines", "lower", "pad_left", "pad_right", "repeat", "replace", "reverse", "split", "split_once", "starts_with", "trim", "trim_end", "trim_start", "upper", "words" })]
  [InlineData("use std.strings.{ split, tr", new[] { "chars", "code", "contains", "count", "ends_with", "from_code", "index_of", "ints", "is_digit", "is_letter", "is_space", "join", "lines", "lower", "pad_left", "pad_right", "repeat", "replace", "reverse", "split_once", "starts_with", "trim", "trim_end", "trim_start", "upper", "words" })]
  [InlineData("  use std.maps.{", new[] { "entries", "filter", "from_entries", "keys", "map_values", "merge", "pop", "update", "values" })]
  [InlineData("use std.nope.{", new string[0])]
  public void CompletionInAUseList_OffersTheModulesMembers(string text, string[] expected)
  {
    Assert.Equal(expected, LabelsAtEnd(text));
  }

  // Past the list, or on a line that only looks like one, the usual rules
  // apply.
  [Theory]
  [InlineData("use std.strings.{ split } ")]
  [InlineData("user.{")]
  public void CompletionOutsideAUseList_OffersTheGeneralList(string text)
  {
    Assert.True(Offers(text, "print"));
  }

  [Theory]
  [InlineData("use std.math\n", "math", ModuleKind)]
  [InlineData("use std.strings -> str\n", "str", ModuleKind)]
  [InlineData("use std.strings.lines\n", "lines", FunctionKind)]
  [InlineData("use std.strings.lines -> ls\n", "ls", FunctionKind)]
  [InlineData("use std.strings.{split -> cut, words}\n", "cut", FunctionKind)]
  [InlineData("use std.strings.{split -> cut, words}\n", "words", FunctionKind)]
  [InlineData("fn double(n: int): int { n * 2 }\n", "double", FunctionKind)]
  [InlineData("1 -> total\n", "total", VariableKind)]
  [InlineData("2 -> mut count\n", "count", VariableKind)]
  [InlineData("5 -> x >> string -> y\n", "x", VariableKind)]
  [InlineData("5 -> x >> string -> y\n", "y", VariableKind)]
  public void TheFilesOwnNames_AreOffered(string text, string label, int kind)
  {
    Assert.Equal(kind, KindOf(CompleteAtEnd(text), label));
  }

  [Theory]
  [InlineData("use std.strings.lines -> ls\n", "lines")]
  [InlineData("use std.strings.{split -> cut}\n", "split")]
  [InlineData("use std.strings -> str\n", "strings")]
  [InlineData("fn f(): none { 1 -> inner }\n", "inner")]
  [InlineData("fn f(p: int): none { }\n", "p")]
  [InlineData("[1] >> for item { item }\n", "item")]
  public void NamesThatDontExistHere_AreNotOffered(string text, string label)
  {
    Assert.False(Offers(text, label));
  }

  [Fact]
  public void EachName_IsOfferedOnce()
  {
    var labels = LabelsAtEnd("1 -> count\n2 -> count\nuse std.strings.lines -> print\n");

    Assert.Equal(labels.Distinct(), labels);
    Assert.Contains("count", labels);
  }

  // The file's meaning of a name wins over the built-in's.
  [Fact]
  public void AVariableNamedLikeABuiltin_IsOfferedAsAVariable()
  {
    Assert.Equal(VariableKind, KindOf(CompleteAtEnd("5 -> length\n"), "length"));
  }

  [Theory]
  [InlineData("1 ->\n")]
  [InlineData("fn (\n")]
  [InlineData("use std.strings.{ -> }\n")]
  public void HalfTypedCode_GivesNoEmptyLabels(string text)
  {
    Assert.DoesNotContain("", LabelsAtEnd(text));
  }

  // A typed space only asks for completions right after a pipe.

  private static string CompletionWithContext(int line, int character, string context) =>
    $$$$"""{"jsonrpc":"2.0","id":9,"method":"textDocument/completion","params":{"textDocument":{"uri":{{{{Json(Uri)}}}}},"position":{"line":{{{{line}}}},"character":{{{{character}}}}},"context":{{{{context}}}}}}""";

  private const string TypedSpace = """{"triggerKind":2,"triggerCharacter":" "}""";

  private const string TypedDot = """{"triggerKind":2,"triggerCharacter":"."}""";

  private const string Invoked = """{"triggerKind":1}""";

  private static JsonElement[] CompleteWith(string text, string context) =>
    CompletionsIn(Run(Initialize, DidOpen(text), CompletionWithContext(0, text.Length, context)));

  [Theory]
  [InlineData("8 >> ")]
  [InlineData("xs >> f(1) >> ")]
  public void ASpaceAfterAPipe_OffersCompletions(string text)
  {
    Assert.Contains(CompleteWith(text, TypedSpace), i => i.GetProperty("label").GetString() == "print");
  }

  [Theory]
  [InlineData("1 + ")]
  [InlineData("a -> ")]
  [InlineData("a > ")]
  [InlineData("fn ")]
  [InlineData(" ")]
  [InlineData("8 >>  ")]
  [InlineData("\"a >> \" ")]
  public void AnyOtherSpace_OffersNothing(string text)
  {
    Assert.Empty(CompleteWith(text, TypedSpace));
  }

  // Asking by hand always gets an answer, and so does a client that sends no
  // context at all.
  [Theory]
  [InlineData("1 + ")]
  [InlineData("a -> ")]
  public void AskingByHand_AfterASpace_OffersTheGeneralList(string text)
  {
    Assert.Contains(CompleteWith(text, Invoked), i => i.GetProperty("label").GetString() == "print");
    Assert.Contains(Complete(text, 0, text.Length), i => i.GetProperty("label").GetString() == "print");
  }

  [Fact]
  public void ATypedDot_StillOffersThePath()
  {
    Assert.Equal(ModuleKind, KindOf(CompleteWith("std.", TypedDot), "io"));
  }

  [Theory]
  [InlineData("""{"triggerKind":"typed"}""")]
  [InlineData("5")]
  public void ABrokenContext_GetsAnEmptyList(string context)
  {
    Assert.Empty(CompleteWith("std.", context));
  }

  // After a pipe only a call target can follow, so of the keywords only for,
  // then and match are offered.
  [Theory]
  [InlineData("8 >> ")]
  [InlineData("8 >>")]
  [InlineData("8 >> dou")]
  [InlineData("8\n  >> ")]
  [InlineData("8\n  >> dou")]
  [InlineData("x >> f >> pri")]
  public void AfterAPipe_OnlyForMatchAndThenAreOfferedAsKeywords(string text)
  {
    var keywords = CompleteAtEnd(text)
      .Where(i => i.GetProperty("kind").GetInt32() == KeywordKind)
      .Select(i => i.GetProperty("label").GetString())
      .Order(StringComparer.Ordinal);

    Assert.Equal(["for", "match", "then"], keywords.Order(StringComparer.Ordinal));
  }

  [Theory]
  [InlineData("print")]
  [InlineData("string")]
  [InlineData("std")]
  [InlineData("double")]
  [InlineData("math")]
  [InlineData("f")]
  public void AfterAPipe_CallTargetsAreOffered(string label)
  {
    const string program = "use std.math\nfn double(n: int): int { n * 2 }\nprint -> f\n8 >> ";

    Assert.True(Offers(program, label));
  }

  [Theory]
  [InlineData("")]
  [InlineData("a > ")]
  [InlineData("a >= ")]
  [InlineData("a -> ")]
  [InlineData("a => ")]
  [InlineData("{ ")]
  public void AnywhereElse_EveryKeywordIsOffered(string text)
  {
    Assert.True(Offers(text, "while"));
    Assert.True(Offers(text, "fn"));
    Assert.True(Offers(text, "for"));
  }

  // The fn snippet: a whole declaration whose body is a todo named after the
  // function, offered only where a declaration can stand, a word at the very
  // start of a line.

  private const string FunctionSnippetLabel = "fn …";

  [Theory]
  [InlineData("")]
  [InlineData("f")]
  [InlineData("fn")]
  [InlineData("x -> y\nfn")]
  public void AtTheStartOfALine_TheFnSnippetIsOffered(string text)
  {
    Assert.True(Offers(text, FunctionSnippetLabel));
  }

  [Theory]
  [InlineData("  fn")]
  [InlineData("{ fn")]
  [InlineData("x >> fn")]
  [InlineData("5 -> fn")]
  [InlineData("std.")]
  public void AnywhereElse_TheFnSnippetIsNotOffered(string text)
  {
    Assert.False(Offers(text, FunctionSnippetLabel));
  }

  [Fact]
  public void TheFnSnippet_InsertsADeclarationWithATodoBody()
  {
    var item = Item("", FunctionSnippetLabel);

    Assert.Equal(15, item.GetProperty("kind").GetInt32());
    Assert.Equal(2, item.GetProperty("insertTextFormat").GetInt32());
    Assert.Equal("fn", item.GetProperty("filterText").GetString());
    Assert.Equal(
      "fn ${1:name}($2): ${3:int} {\n  ${4:\"${1:name}\" >> todo}\n}$0",
      item.GetProperty("insertText").GetString());
  }

  // The keyword stays next to the snippet, for writing a declaration by hand.
  [Fact]
  public void TheFnKeyword_IsStillOfferedNextToTheSnippet()
  {
    var items = Complete("", 0, 0);

    Assert.Equal(KeywordKind, KindOf(items, "fn"));
  }

  // Filled in the way the editor would, the snippet is a program that checks
  // cleanly and stops at the todo with the function's name.
  [Fact]
  public void TheFnSnippet_FilledIn_RunsUpToItsTodo()
  {
    const string source = """
      fn part2(lines: [string]): int {
        "part2" >> todo
      }

      ["a"] >> part2 >> print
      """;

    var output = new StringWriter { NewLine = "\n" };
    var error = Assert.Single(Pipeline.Run(source, output));

    Assert.Equal("not implemented yet: part2", error.Message);
  }

  // Other items send no snippet fields.
  [Fact]
  public void OtherItems_HaveNoInsertText()
  {
    var item = Item("", "print");

    Assert.False(item.TryGetProperty("insertText", out _));
    Assert.False(item.TryGetProperty("insertTextFormat", out _));
    Assert.False(item.TryGetProperty("filterText", out _));
  }

  // Completion details: a built-in shows its signature next to it and its
  // documentation as Markdown. With one shape the documentation is the doc
  // text alone, since the detail already shows the signature; with several,
  // the detail shows the first and the documentation each shape as a fors
  // code block followed by its doc.

  // Locals: the parameters and names bound around the cursor, as far as
  // they are visible, with their types.

  private static JsonElement[] CompleteAt(string marked)
  {
    var (text, line, character) = Cursor(marked);
    return Complete(text, line, character);
  }

  private static string[] LabelsAt(string marked) =>
    [.. CompleteAt(marked).Where(i => !IsImport(i)).Select(i => i.GetProperty("label").GetString()!)];

  [Theory]
  [InlineData("fn f(count: int): int {\n  c^\n}", "count", "count: int")]
  [InlineData("fn f(xs: [string]): int {\n  xs >> length -> total\n  t^\n}", "total", "total: int")]
  [InlineData("fn f(): int {\n  0 -> mut total\n  t^\n}", "total", "mut total: int")]
  [InlineData("[\"a\"] >> for word {\n  w^\n}", "word", "word: string")]
  [InlineData("5 >> then n { n^ }", "n", "n: int")]
  [InlineData("{\n  1 -> inner\n  i^\n}", "inner", "inner: int")]
  [InlineData("[1] >> std.lists.map(fn(item) { i^ })", "item", "item: int")]
  [InlineData("fn f(a: int, b: string) {\n  ^\n}", "b", "b: string")]
  public void ALocal_IsOfferedWithItsType(string marked, string label, string detail)
  {
    var item = CompleteAt(marked).Single(i => i.GetProperty("label").GetString() == label);

    Assert.Equal(6, item.GetProperty("kind").GetInt32());
    Assert.Equal(detail, Detail(item));
  }

  // Only where it can be used: not before its bind, not after its block,
  // not in another function.
  [Theory]
  [InlineData("fn f(): int {\n  t^\n  0 -> total\n  total\n}", "total")]
  [InlineData("{\n  1 -> inner\n}\ni^", "inner")]
  [InlineData("fn f(count: int): int { count }\nfn g(): int {\n  c^\n}", "count")]
  [InlineData("[1] >> for x { x }\nx^", "x")]
  [InlineData("fn f(a: int): int { a }^", "a")]
  public void ALocal_IsOnlyOfferedWhereItIsVisible(string marked, string label)
  {
    Assert.DoesNotContain(label, LabelsAt(marked));
  }

  // The innermost one wins, also over a top-level name or a built-in.
  [Fact]
  public void AnInnerLocal_ShadowsTheOuterOne()
  {
    var items = CompleteAt("\"top\" -> name\nfn f(name: int): int {\n  { [true] -> name\n  n^ }\n}");
    var name = Assert.Single(items, i => i.GetProperty("label").GetString() == "name");

    Assert.Equal("name: [bool]", Detail(name));
  }

  [Fact]
  public void ALocalNamedLikeABuiltin_IsTheLocal()
  {
    var items = CompleteAt("fn f(length: string): int {\n  le^\n}");

    Assert.Equal("length: string", Detail(Assert.Single(items, i => i.GetProperty("label").GetString() == "length")));
  }

  // A file being typed is usually broken, and locals are still offered.
  [Fact]
  public void Locals_AreOfferedInABrokenFile()
  {
    Assert.Contains("count", LabelsAt("fn f(count: int): int {\n  1 + \n  c^\n"));
  }

  // Structs: `p.` offers p's fields, also through a field (`r.pos.`), and
  // the general list offers the file's structs.
  [Theory]
  [InlineData("struct P { x: int, y: string }\nP(x: 1, y: \"a\") -> p\np.^", new[] { "x", "y" })]
  [InlineData("struct P { x: int }\nstruct R { pos: P }\nR(pos: P(x: 1)) -> r\nr.pos.^", new[] { "x" })]
  [InlineData("struct P { x: int }\nfn f(p: P): int {\n  p.^\n}", new[] { "x" })]
  [InlineData("struct B[T] { value: T, n: int }\nB(value: \"a\", n: 1) -> b\nb.^", new[] { "n", "value" })]
  public void AfterAStruct_ItsFieldsAreOffered(string marked, string[] fields)
  {
    var items = CompleteAt(marked);

    Assert.Equal(fields, items.Select(i => i.GetProperty("label").GetString()!).Order(StringComparer.Ordinal));
    Assert.All(items, i => Assert.Equal(5, i.GetProperty("kind").GetInt32()));
  }

  // Only a value the name has where the cursor is: a struct's field or
  // another function's parameter of the name is no value there (`db.` for a
  // module db, beside a field `db: sqlite.Db`).
  [Theory]
  [InlineData("struct P { q: int }\nstruct S { x: P }\nx.^")]
  [InlineData("struct P { q: int }\nfn f(x: P): int { 0 }\nx.^")]
  [InlineData("struct P { q: int }\nfn f(): int {\n  P(q: 1) -> x\n  0\n}\nx.^")]
  public void ANameThatIsNoValueThere_OffersNoFields(string marked)
  {
    Assert.DoesNotContain("q", CompleteAt(marked).Select(i => i.GetProperty("label").GetString()));
  }

  [Fact]
  public void AStruct_IsOfferedByName()
  {
    var item = CompleteAt("struct Point { x: int }\nPo^").Single(i => i.GetProperty("label").GetString() == "Point");

    Assert.Equal(22, item.GetProperty("kind").GetInt32());
    Assert.Equal("struct Point { x: int }", Detail(item));
  }

  private static JsonElement Item(string text, string label) =>
    CompleteAtEnd(text).Single(i => i.GetProperty("label").GetString() == label);

  private static string Detail(JsonElement item) => item.GetProperty("detail").GetString()!;

  private static string Markdown(JsonElement item)
  {
    var documentation = item.GetProperty("documentation");
    Assert.Equal("markdown", documentation.GetProperty("kind").GetString());
    return documentation.GetProperty("value").GetString()!;
  }

  [Fact]
  public void AModuleNative_ShowsItsSignatureAndDocumentation()
  {
    var split = Item("std.strings.", "split");

    Assert.Equal("fn split(text: string, separator: string): [string]", Detail(split));
    Assert.Equal(
      "Splits the text at every `separator`, keeping empty items.\n"
      + "An empty separator is an error; use `chars` to split into characters.",
      Markdown(split));
  }

  [Fact]
  public void APreludeNative_ShowsItsSignatureAndDocumentation()
  {
    var print = Item("pr", "print");

    Assert.Equal("fn print[T](value: T): none", Detail(print));
    Assert.Equal("Writes the value followed by a line break.", Markdown(print));
  }

  [Fact]
  public void ANativeWithOneOtherShape_SaysOverload()
  {
    Assert.Equal("fn set[T](items: [T], index: int, item: T): [T] (+1 overload)", Detail(Item("se", "set")));
  }

  [Fact]
  public void ANativeWithSeveralShapes_ShowsTheFirstAndCountsTheOthers()
  {
    Assert.Equal("fn get[T](items: [T], index: int): T? (+3 overloads)", Detail(Item("ge", "get")));
  }

  [Fact]
  public void ANativeWithSeveralShapes_DocumentsEachAsACodeBlock()
  {
    var markdown = Markdown(Item("in", "int"));

    Assert.Equal(
      "```fors\nfn int(text: string): int\n```\n"
      + "Parses a whole number such as \"42\", \"-7\" or \"+3\".\n"
      + "Anything else is an error, surrounding spaces included.\n"
      + "\n"
      + "```fors\nfn int(number: int): int\n```\n"
      + "Gives the number back unchanged.\n"
      + "\n"
      + "```fors\nfn int(number: float): int\n```\n"
      + "Drops the fraction, rounding toward zero: `2.7 >> int` is 2, `-2.7 >> int`\n"
      + "is -2. `nan`, `inf` and numbers too large for an int are an error.\n",
      markdown);
  }

  [Fact]
  public void EveryShape_AppearsInTheDocumentation()
  {
    var markdown = Markdown(Item("ge", "get"));

    Assert.Contains("fn get[T](items: [T], index: int): T", markdown);
    Assert.Contains("fn get(numbers: range, index: int): int", markdown);
    Assert.Contains("fn get[K, V](entries: [K: V], key: K): V", markdown);
  }

  // Every built-in offered gets details, wherever it is offered.
  [Theory]
  [InlineData("")]
  [InlineData("std.strings.")]
  [InlineData("std.lists.")]
  [InlineData("std.maps.")]
  [InlineData("use std.math\nmath.")]
  [InlineData("use std.strings -> s\ns.")]
  public void EveryBuiltinOffered_HasDetails(string text)
  {
    var builtins = CompleteAtEnd(text)
      .Where(i => i.GetProperty("kind").GetInt32() == FunctionKind)
      .ToList();

    Assert.NotEmpty(builtins);
    Assert.All(builtins, i =>
    {
      Assert.StartsWith("fn ", Detail(i));
      Assert.NotEqual("", Markdown(i));
    });
  }

  // Keywords and modules have no details, and the fields are left out
  // rather than sent as null.
  [Theory]
  [InlineData("", "while")]
  [InlineData("", "std")]
  [InlineData("std.", "strings")]
  public void OtherItems_HaveNoDetails(string text, string label)
  {
    var item = Item(text, label);

    Assert.False(item.TryGetProperty("detail", out _));
    Assert.False(item.TryGetProperty("documentation", out _));
  }

  // The file's own names have what hover shows: the type checker's line as
  // the detail, and a function's comments as its documentation.
  [Theory]
  [InlineData("5 -> count\n", "count", "count: int")]
  [InlineData("[\"a\"] -> mut names\n", "names", "mut names: [string]")]
  [InlineData("fn mine() {}\n", "mine", "fn mine()")]
  [InlineData("fn double(n: int): int { n * 2 }\n", "double", "fn double(n: int): int")]
  [InlineData("fn(x: int): int { x } -> f\n", "f", "f: fn(int): int")]
  public void TheFilesOwnNames_HaveTheirTypes(string text, string label, string detail)
  {
    Assert.Equal(detail, Detail(Item(text, label)));
  }

  [Fact]
  public void AFunctionOfTheFile_HasItsComments()
  {
    var item = Item("# Doubles a number.\nfn double(n: int): int { n * 2 }\n", "double");

    Assert.Equal("Doubles a number.", Markdown(item));
  }

  [Fact]
  public void AVariableOfTheFile_HasNoDocumentation()
  {
    Assert.False(Item("5 -> count\n", "count").TryGetProperty("documentation", out _));
  }

  // A name bound twice at the top level shows its last binding, the one the
  // rest of the file sees.
  [Fact]
  public void ANameBoundTwice_ShowsItsLastBinding()
  {
    Assert.Equal("count: string", Detail(Item("5 -> count\n\"five\" -> count\n", "count")));
  }

  // Hover: a request, so it is always answered, with null when there is
  // nothing to show. The word under the cursor and the path before it (with
  // module aliases resolved) name a built-in, a module or the std
  // namespace. The range covers only the hovered word.

  private static string HoverRequest(int line, int character, string uri = Uri) =>
    $$$$"""{"jsonrpc":"2.0","id":10,"method":"textDocument/hover","params":{"textDocument":{"uri":{{{{Json(uri)}}}}},"position":{"line":{{{{line}}}},"character":{{{{character}}}}}}}""";

  private static JsonElement HoverIn(Session session) =>
    session.Responses
      .Single(r => r.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.GetInt32() == 10)
      .GetProperty("result");

  // The hover at the ^ in the text; the ^ itself is removed first.
  private static JsonElement HoverAt(string marked)
  {
    var (text, line, character) = Cursor(marked);
    return HoverIn(Run(Initialize, DidOpen(text), HoverRequest(line, character)));
  }

  private static (string Text, int Line, int Character) Cursor(string marked)
  {
    var index = marked.IndexOf('^');
    Assert.True(index >= 0, "the text has no ^");
    var before = marked[..index];
    var line = before.Count(c => c == '\n');
    var character = index - (before.LastIndexOf('\n') + 1);
    return (marked.Remove(index, 1), line, character);
  }

  private static string HoverMarkdown(JsonElement hover)
  {
    var contents = hover.GetProperty("contents");
    Assert.Equal("markdown", contents.GetProperty("kind").GetString());
    return contents.GetProperty("value").GetString()!;
  }

  private static (int, int, int, int) HoverRange(JsonElement hover) => Range(hover);

  private static string ModuleBlock(string path) => $"```fors\nmodule {path}\n```\n";

  [Fact]
  public void Initialize_AdvertisesHover()
  {
    var capabilities = Single(Initialize).GetProperty("result").GetProperty("capabilities");

    Assert.True(capabilities.GetProperty("hoverProvider").GetBoolean());
  }

  // Built-ins

  // Hover always shows the signature as a code block, even for one shape,
  // since it has no separate detail line. Outside a call it is the
  // declaration as written.
  [Fact]
  public void APreludeBuiltin_ShowsItsSignatureAndDocumentation()
  {
    Assert.Equal(
      "```fors\nfn print[T](value: T): none\n```\nWrites the value followed by a line break.\n",
      HoverMarkdown(HoverAt("pr^int -> p")));
  }

  // At a call, hover shows the shape the call used, with the types its
  // arguments gave the type parameters, and that shape's documentation.
  [Theory]
  [InlineData("1 >> pr^int", "fn print(value: int): none")]
  [InlineData("[\"a\": [1]] -> roles\nroles >> get(\"a\") >> pr^int", "fn print(value: [int]?): none")]
  [InlineData("[\"a\": [1]] -> roles\nroles >> g^et(\"a\")", "fn get(entries: [string: [int]], key: string): [int]?")]
  [InlineData("[1, 2] >> g^et(0)", "fn get(items: [int], index: int): int?")]
  [InlineData("(1..3) >> g^et(0)", "fn get(numbers: range, index: int): int?")]
  [InlineData("[] >> pu^sh(\"a\")", "fn push(items: [string], item: string): [string]")]
  [InlineData("5 >> d^bg", "fn dbg(value: int): int")]
  [InlineData("\"5\" >> i^nt", "fn int(text: string): int")]
  [InlineData("5 >> i^nt", "fn int(number: int): int")]
  [InlineData("[\"b\"] >> std.lists.so^rt", "fn sort(items: [string]): [string]")]
  [InlineData("[\"a\": 1] >> std.maps.ke^ys", "fn keys(entries: [string: int]): [string]")]
  [InlineData("use std.maps.keys\n[\"a\": 1] >> ke^ys", "fn keys(entries: [string: int]): [string]")]
  public void ANativeCall_ShowsTheShapeItUsedWithItsTypes(string marked, string detail)
  {
    Assert.StartsWith($"```fors\n{detail}\n```\n", HoverMarkdown(HoverAt(marked)));
  }

  // A type parameter nothing pinned down keeps its name, listed after the
  // function's name as in the declaration.
  [Theory]
  [InlineData("[] >> pu^sh(unknown_name)", "fn push[T](items: [T], item: T): [T]")]
  [InlineData("unknown_name >> pr^int", "fn print[T](value: T): none")]
  [InlineData("[:] >> std.maps.ke^ys", "fn keys[K, V](entries: [K: V]): [K]")]
  public void ATypeParameterNothingPinnedDown_KeepsItsName(string marked, string detail)
  {
    Assert.StartsWith($"```fors\n{detail}\n```\n", HoverMarkdown(HoverAt(marked)));
  }

  [Fact]
  public void ANativeCall_ShowsTheDocumentationOfTheShapeItUsed()
  {
    Assert.Equal(
      "```fors\nfn int(number: int): int\n```\nGives the number back unchanged.\n",
      HoverMarkdown(HoverAt("5 >> i^nt")));
  }

  // Only the name the native was called by is the call: the module path
  // before it keeps its own hover.
  [Fact]
  public void ACallsRange_IsTheNativesName()
  {
    var (_, line, _) = Cursor("[\"b\"] >> std.lists.so^rt");

    Assert.Equal((line, 19, line, 23), HoverRange(HoverAt("[\"b\"] >> std.lists.so^rt")));
    Assert.StartsWith("```fors\nmodule std.lists", HoverMarkdown(HoverAt("[\"b\"] >> std.li^sts.sort")));
  }

  // With several shapes and an unknown first argument no shape was picked,
  // so hover lists every shape, as outside a call.
  [Fact]
  public void ACallThatPickedNoShape_ShowsEveryShape()
  {
    var markdown = HoverMarkdown(HoverAt("unknown_name >> g^et(0)"));

    Assert.Contains("fn get[T](items: [T], index: int): T", markdown);
    Assert.Contains("fn get[K, V](entries: [K: V], key: K): V", markdown);
  }

  [Fact]
  public void ABuiltinWithSeveralShapes_ShowsEachShape()
  {
    Assert.Equal(
      "```fors\nfn int(text: string): int\n```\n"
      + "Parses a whole number such as \"42\", \"-7\" or \"+3\".\n"
      + "Anything else is an error, surrounding spaces included.\n"
      + "\n"
      + "```fors\nfn int(number: int): int\n```\n"
      + "Gives the number back unchanged.\n"
      + "\n"
      + "```fors\nfn int(number: float): int\n```\n"
      + "Drops the fraction, rounding toward zero: `2.7 >> int` is 2, `-2.7 >> int`\n"
      + "is -2. `nan`, `inf` and numbers too large for an int are an error.\n",
      HoverMarkdown(HoverAt("i^nt -> to_number")));
  }

  [Fact]
  public void EveryShape_IsShownInOrder()
  {
    var markdown = HoverMarkdown(HoverAt("ge^t -> g"));
    var shapes = new[]
    {
      "fn get[T](items: [T], index: int): T",
      "fn get(numbers: range, index: int): int",
      "fn get[K, V](entries: [K: V], key: K): V",
    };

    var positions = shapes.Select(s => markdown.IndexOf(s, StringComparison.Ordinal)).ToList();
    Assert.All(positions, p => Assert.True(p >= 0));
    Assert.Equal(positions.Order(), positions);
  }

  // Hover and completion show the same documentation for several shapes.
  [Fact]
  public void SeveralShapes_ReadTheSameAsInCompletion()
  {
    Assert.Equal(Markdown(Item("in", "int")), HoverMarkdown(HoverAt("i^nt")));
  }

  [Theory]
  [InlineData("x >> std.strings.sp^lit(\",\")")]
  [InlineData("std.strings.spli^t(x, \",\")")]
  [InlineData("use std.strings\nx >> strings.sp^lit(\",\")")]
  [InlineData("use std.strings -> str\nx >> str.spl^it(\",\")")]
  [InlineData("use std.strings\nfn f(x: string): [string] {\n  x >> strings.^split(\",\")\n}")]
  public void AModuleMember_ByItsPathOrAnAlias_ShowsItsSignature(string marked)
  {
    Assert.StartsWith(
      "```fors\nfn split(text: string, separator: string): [string]\n```\nSplits the text",
      HoverMarkdown(HoverAt(marked)));
  }

  [Theory]
  [InlineData("std.math.cl^amp(5, 0, 10)", "fn clamp(value: int, low: int, high: int): int")]
  [InlineData("std.strings.tr^im(\"x\")", "fn trim(text: string): string")]
  [InlineData("m >> std.maps.k^eys", "fn keys[K, V](entries: [K: V]): [K]")]
  [InlineData("xs >> std.lists.su^m", "fn sum[T: Number](numbers: [T]): T")]
  public void EveryModule_HasHover(string marked, string signature)
  {
    Assert.Contains($"```fors\n{signature}\n```\n", HoverMarkdown(HoverAt(marked)));
  }

  // The same name in two modules: the path decides which one.
  [Fact]
  public void TheSameNameInTwoModules_FollowsThePath()
  {
    Assert.Contains("fn max(a: int, b: int): int", HoverMarkdown(HoverAt("std.math.ma^x(1, 2)")));
    Assert.Contains("fn max(items: [int]): int", HoverMarkdown(HoverAt("[1] >> std.lists.ma^x")));
  }

  // Modules and the std namespace

  [Fact]
  public void AModule_ShowsItsHeader()
  {
    Assert.Equal(
      ModuleBlock("std.strings")
      + "\nTaking text apart. After `use std.strings`, write `text >> strings.lines`.",
      HoverMarkdown(HoverAt("std.str^ings.split(x, \",\")")));
  }

  [Theory]
  [InlineData("use std.str^ings")]
  [InlineData("use std.strings\nstr^ings.trim(x)")]
  [InlineData("use std.strings\nx >> st^rings.trim")]
  [InlineData("use std.strings -> st^r")]
  [InlineData("use std.strings -> str\nx >> st^r.trim")]
  [InlineData("use std.st^rings.{trim}")]
  [InlineData("use std.st^rings.split")]
  public void AModule_ByItsPathOrAnAlias_ShowsItsHeader(string marked)
  {
    Assert.StartsWith(ModuleBlock("std.strings") + "\nTaking text apart.", HoverMarkdown(HoverAt(marked)));
  }

  [Theory]
  [InlineData("std.lists", "Sorting, summing and transforming lists.\n\nA range given where a list of ints is wanted is "
    + "the list of its ints:\n`0..6 >> lists.find(fn(k) { k * k > 10 })` is `4`.")]
  [InlineData("std.maps", "Views of a map's keys, values and entries.")]
  [InlineData("std.math", "Arithmetic on numbers: ints, and floats where it says so.")]
  public void EveryModule_ShowsItsOwnHeader(string path, string header)
  {
    // The cursor on the module's last character.
    var marked = path[..^1] + "^" + path[^1];

    Assert.Equal(ModuleBlock(path) + "\n" + header, HoverMarkdown(HoverAt(marked)));
  }

  // A namespace of the standard library's own folders lists each module
  // once, with the first sentence of its header, its lines joined.
  [Fact]
  public void StdTime_ListsItsModulesOnce_WithTheirFirstSentences()
  {
    Assert.Equal(
      "```fors\nnamespace std.time\n```\n"
      + "\n"
      + "- `std.time.date_times`: A date and a time of day together, without a time zone.\n"
      + "- `std.time.dates`: Calendar dates without a time or a time zone, in the Gregorian calendar.\n"
      + "- `std.time.durations`: Amounts of time.\n"
      + "- `std.time.times`: Times of day without a date or a time zone.\n"
      + "- `std.time.timestamps`: Moments, independent of any calendar or time zone.\n"
      + "- `std.time.zones`: Time zones by their IANA names, such as `Europe/Stockholm`, with every offset and daylight saving change each has had and will have.\n",
      HoverMarkdown(HoverAt("use std.time.dates\nstd.ti^me.dates.today()")));
  }

  [Fact]
  public void Std_ListsItsModulesWithTheirFirstSentences()
  {
    Assert.Equal(
      "```fors\nnamespace std\n```\n"
      + "\n"
      + "- `std.binary`: Bytes as text, as a list of ints, as hex and as base64, and searching them.\n"
      + "- `std.bits`: An int's bits, for checksums, hashes, flags and binary formats: `xor`, `and`, `or`, `not` and shifts, on the 64 bits of an int in two's complement.\n"
      + "- `std.crypto`: Digests, signatures, secure random bytes and password hashes.\n"
      + "- `std.env`: The program's environment: its environment variables and its arguments.\n"
      + "- `std.floats`: Numbers with a fraction.\n"
      + "- `std.http`: Serving HTTP: a handler is a function from a Request to a Response, both plain data, so a test calls it with no server.\n"
      + "- `std.io`\n"
      + "- `std.js`: Talking to the page a program runs in, when it is built for WebAssembly (`fors build --target wasm`); on the VM or natively there is no page, and these are runtime errors.\n"
      + "- `std.json`: Reading and writing JSON.\n"
      + "- `std.lists`: Sorting, summing and transforming lists.\n"
      + "- `std.log`: Logging: lines with a time, a level, a message and fields, for people reading a terminal or for log collectors reading JSON.\n"
      + "- `std.maps`: Views of a map's keys, values and entries.\n"
      + "- `std.math`: Arithmetic on numbers: ints, and floats where it says so.\n"
      + "- `std.net`: Talking over TCP: listening for connections, connecting to a host, and reading and writing what goes between.\n"
      + "- `std.panics`: Containing a runtime error at a boundary, such as a request, a job or a test.\n"
      + "- `std.paths`: Taking paths apart and putting them together, as text.\n"
      + "- `std.project`: Projects: their file, and paths inside them.\n"
      + "- `std.reflect`: Reading types while compiling.\n"
      + "- `std.regex`: Regular expressions: patterns that find text and take it apart.\n"
      + "- `std.results`: Working with a `Result` past `match`, `?` and `?>>`: changing its error, or trying something else when it failed.\n"
      + "- `std.seqs`: Lazy sequences: items worked out one at a time, only when they are asked for.\n"
      + "- `std.sets`: Making sets and combining them.\n"
      + "- `std.sqlite`: SQLite databases: tables in a file (or in memory), read and changed with SQL.\n"
      + "- `std.strings`: Taking text apart.\n"
      + "- `std.tasks`: Running work side by side.\n"
      + "- `std.time`\n",
      HoverMarkdown(HoverAt("s^td.strings.split(x, \",\")")));
  }

  [Theory]
  [InlineData("^std")]
  [InlineData("st^d")]
  [InlineData("use ^std.math")]
  [InlineData("x >> s^td.math.abs")]
  public void Std_HasTheSameHoverEverywhere(string marked)
  {
    Assert.StartsWith("```fors\nnamespace std\n```\n", HoverMarkdown(HoverAt(marked)));
  }

  // The range

  // Each segment of a path is its own word: the range covers only the
  // hovered one, so moving to the next segment asks again.
  [Theory]
  [InlineData("x >> ^std.strings.split", 5, 8, "namespace std")]
  [InlineData("x >> st^d.strings.split", 5, 8, "namespace std")]
  [InlineData("x >> std.^strings.split", 9, 16, "module std.strings")]
  [InlineData("x >> std.strings^.split", -1, -1, null)]
  [InlineData("x >> std.string^s.split", 9, 16, "module std.strings")]
  [InlineData("x >> std.strings.^split", 17, 22, "fn split")]
  [InlineData("x >> std.strings.spli^t", 17, 22, "fn split")]
  public void TheRange_IsTheHoveredWord(string marked, int start, int end, string? shows)
  {
    var hover = HoverAt(marked);

    if (shows is null)
    {
      Assert.Equal(JsonValueKind.Null, hover.ValueKind);
      return;
    }

    Assert.Equal((0, start, 0, end), HoverRange(hover));
    Assert.Contains(shows, HoverMarkdown(hover));
  }

  [Fact]
  public void TheRange_IsOnTheHoveredLine()
  {
    Assert.Equal((2, 5, 2, 10), HoverRange(HoverAt("1 -> x\n\nx >> pr^int")));
  }

  [Fact]
  public void WindowsLineEndings_KeepTheColumns()
  {
    Assert.Equal((1, 5, 1, 10), HoverRange(HoverAt("1 -> x\r\nx >> pri^nt\r\n")));
  }

  // Characters are UTF-16 units, so an emoji counts two.
  [Fact]
  public void Characters_AreUtf16Units()
  {
    Assert.Equal((0, 8, 0, 13), HoverRange(HoverAt("\"👋\" >> pr^int")));
  }

  [Fact]
  public void AWordWithUnderscores_IsOneWord()
  {
    var hover = HoverAt("\"f\" >> std.strings.trim^_start");

    Assert.Equal((0, 19, 0, 29), HoverRange(hover));
    Assert.Contains("fn trim_start", HoverMarkdown(hover));
  }

  // Nothing to show

  [Theory]
  [InlineData("1 >>^ print")]
  [InlineData("1 ^>> print")]
  [InlineData("x >> std^.strings")]
  [InlineData("4^2 >> print")]
  [InlineData("1..^n")]
  [InlineData("fo^o(1)")]
  [InlineData("wh^ile x { }")]
  [InlineData("x >> strings.tr^im")]
  [InlineData("x >> std.strings.tr^imm")]
  [InlineData("x >> std.str^ng.trim")]
  [InlineData("x >> std.pr^int")]
  [InlineData("print(^)")]
  [InlineData("print^(1)")]
  [InlineData("^")]
  public void NothingKnown_HasNoHover(string marked)
  {
    Assert.Equal(JsonValueKind.Null, HoverAt(marked).ValueKind);
  }

  [Theory]
  [InlineData(0, 11)]
  [InlineData(0, 50)]
  [InlineData(3, 0)]
  [InlineData(-1, 0)]
  [InlineData(0, -1)]
  public void APositionOutsideTheText_HasNoHover(int line, int character)
  {
    var session = Run(Initialize, DidOpen("1 >> print"), HoverRequest(line, character));

    Assert.Equal(JsonValueKind.Null, HoverIn(session).ValueKind);
  }

  [Fact]
  public void AnEmptyLine_HasNoHover()
  {
    Assert.Equal(JsonValueKind.Null, HoverAt("1 >> print\n^\n2 >> print").ValueKind);
  }

  // Hover reads the latest text.
  [Fact]
  public void Hover_FollowsChanges()
  {
    var session = Run(Initialize, DidOpen("1 >> foo"), DidChange("1 >> print"), HoverRequest(0, 7));

    Assert.Contains("fn print", HoverMarkdown(HoverIn(session)));
  }

  [Fact]
  public void AnUnopenedDocument_HasNoHover()
  {
    var session = Run(Initialize, HoverRequest(0, 0, "file:///home/fors/other.fors"));

    Assert.Equal(JsonValueKind.Null, HoverIn(session).ValueKind);
    Assert.Contains("not opened", session.Log);
  }

  [Fact]
  public void AClosedDocument_HasNoHover()
  {
    var session = Run(Initialize, DidOpen("print"), DidClose(), HoverRequest(0, 2));

    Assert.Equal(JsonValueKind.Null, HoverIn(session).ValueKind);
  }

  [Theory]
  [InlineData("")]
  [InlineData(""","params":{}""")]
  [InlineData(""","params":{"position":{"line":0,"character":0}}""")]
  [InlineData(""","params":{"textDocument":{"uri":"file:///home/fors/test.fors"}}""")]
  [InlineData(""","params":{"textDocument":{"uri":5},"position":{"line":0,"character":0}}""")]
  [InlineData(""","params":[1]""")]
  public void BrokenParams_StillGetAnAnswer(string parameters)
  {
    var request = $$"""{"jsonrpc":"2.0","id":10,"method":"textDocument/hover"{{parameters}}}""";
    var session = Run(Initialize, DidOpen("print"), request, HoverRequest(0, 2));

    var answers = session.Responses
      .Where(r => r.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.GetInt32() == 10)
      .ToList();

    Assert.Equal(2, answers.Count);
    Assert.Equal(JsonValueKind.Null, answers[0].GetProperty("result").ValueKind);
    Assert.Contains("fn print", HoverMarkdown(answers[1].GetProperty("result")));
  }

  // A hover with nothing to show still sends "result": null, as every
  // response must have a result.
  [Fact]
  public void NoHover_IsSentAsANullResult()
  {
    var response = HoverIn(Run(Initialize, DidOpen("x"), HoverRequest(0, 0)));

    Assert.Equal(JsonValueKind.Null, response.ValueKind);
  }

  // Names a use brings in bare: list items, single names and renames, in
  // the use line and later in the file.
  [Theory]
  [InlineData("use std.strings.{tr^im}")]
  [InlineData("use std.strings.{split, tr^im}")]
  [InlineData("use std.strings.{\n  split,\n  tr^im,\n}")]
  [InlineData("use std.strings.{trim}\nx >> tr^im")]
  [InlineData("use std.strings.trim\nx >> tr^im")]
  [InlineData("use std.strings.trim -> cl^ean")]
  [InlineData("use std.strings.trim -> clean\nx >> cle^an")]
  [InlineData("use std.strings.{trim -> cl^ean}")]
  [InlineData("use std.strings.{trim -> clean}\nx >> cle^an")]
  [InlineData("use std.strings.{tr^im -> clean}")]
  [InlineData("use std.strings.{trim}\nfn f(x: string): string {\n  x >> tr^im\n}")]
  public void AUsedName_ShowsItsBuiltin(string marked)
  {
    Assert.StartsWith("```fors\nfn trim(text: string): string\n```\n", HoverMarkdown(HoverAt(marked)));
  }

  [Theory]
  [InlineData("use std.strings.{tr^im -> clean}", 17, 21)]
  [InlineData("use std.strings.{trim -> cl^ean}", 25, 30)]
  [InlineData("use std.strings.{\n  tr^im\n}", 2, 6)]
  public void AUsedNamesRange_IsThatName(string marked, int start, int end)
  {
    var (_, line, _) = Cursor(marked);

    Assert.Equal((line, start, line, end), HoverRange(HoverAt(marked)));
  }

  // A rename replaces the original name, and a used name may replace a
  // prelude built-in.
  [Fact]
  public void ARenamedName_IsNoLongerTheBuiltin()
  {
    Assert.Equal(JsonValueKind.Null, HoverAt("use std.strings.{trim -> clean}\nx >> tr^im").ValueKind);
    Assert.Contains("fn lines", HoverMarkdown(HoverAt("use std.strings.lines -> print\nx >> pr^int")));
  }

  [Theory]
  [InlineData("use std.strings.{tri^mm}")]
  [InlineData("use std.strng.{tr^im}")]
  [InlineData("use std.strng.trim -> cl^ean")]
  [InlineData("use std.strng.trim -> clean\nx >> cle^an")]
  public void AUseOfSomethingUnknown_HasNoHover(string marked)
  {
    Assert.Equal(JsonValueKind.Null, HoverAt(marked).ValueKind);
  }

  // A name used twice is a compile error, but the file is still hovered.
  [Fact]
  public void ANameUsedTwice_ShowsTheFirst()
  {
    Assert.Contains(
      "fn max[T: Ordered](a: T, b: T): T",
      HoverMarkdown(HoverAt("use std.math.max\nuse std.lists.max\nma^x(1, 2)")));
  }

  // Hover on the program's own names: the type checker's view of each name,
  // at its declaration and its uses, with its scope, labelled with what kind
  // of name it is unless its line says so (`fn`).

  [Theory]
  [InlineData("5 -> co^unt", "(global) count: int")]
  [InlineData("0 -> mut count\ncou^nt + 1", "(global) mut count: int")]
  [InlineData("[1, 2] -> xs\nx^s >> print", "(global) xs: [int]")]
  [InlineData("[\"a\": 1] -> ages\nag^es >> print", "(global) ages: [string: int]")]
  [InlineData("\"a\" -> mut s\n\"b\" => ^s", "(global) mut s: string")]
  [InlineData("none -> mut best\nbe^st >> print", "(global) mut best: unknown")]
  [InlineData("fn(x: int): int { x } -> ^f", "(global) f: fn(int): int")]
  [InlineData("fn dou^ble(n: int): int { n * 2 }", "fn double(n: int): int")]
  [InlineData("fn double(n: int): int { n * 2 }\n5 >> dou^ble", "fn double(n: int): int")]
  [InlineData("fn double(^n: int): int { n * 2 }", "(parameter) n: int")]
  [InlineData("fn double(n: int): int { ^n * 2 }", "(parameter) n: int")]
  [InlineData("[1, 2] >> for ^x { x }", "(local) x: int")]
  [InlineData("[1, 2] >> for x { ^x }", "(local) x: int")]
  [InlineData("\"a\" >> then ^w { w }", "(local) w: string")]
  [InlineData("1..3 >> for i { i } -> squ^ares", "(global) squares: [int]")]
  [InlineData("\"a\" -> print\npr^int", "(global) print: string")]
  [InlineData("1 -> x\n{ \"a\" -> x\n  ^x }", "(local) x: string")]
  [InlineData("1 -> x\n{ \"a\" -> x }\n^x", "(global) x: int")]
  [InlineData("5 -> count\ncou^nt +", "(global) count: int")]
  [InlineData("fn f(): int {\n  1 -> o^ne\n  one\n}", "(local) one: int")]
  [InlineData("fn f(): int {\n  fn tw^ice(n: int): int { n * 2 }\n  3 >> twice\n}", "(local) fn twice(n: int): int")]
  [InlineData("fn f(): int {\n  fn twice(n: int): int { n * 2 }\n  3 >> tw^ice\n}", "(local) fn twice(n: int): int")]
  [InlineData("fn f(): int {\n  fn fact(n: int): int { if n < 2 { 1 } else { n * fa^ct(n - 1) } }\n  fact(3)\n}",
    "(local) fn fact(n: int): int")]
  [InlineData("struct P { x: int }\nP(x: 1) -> p\np.^x >> print", "(field) x: int")]
  [InlineData("struct P { ^x: int }", "(field) x: int")]
  public void AProgramsOwnName_ShowsItsType(string marked, string detail)
  {
    Assert.Equal($"```fors\n{detail}\n```", HoverMarkdown(HoverAt(marked)));
  }

  // At a call, a generic function shows the types this call gave it, as a
  // native does; a type parameter nothing pinned down keeps its name. Its
  // declaration, and the function used as a value, show it as written.
  [Theory]
  [InlineData("fn first[T](xs: [T]): T { xs >> get(0) >> expect(\"empty\") }\n[1] >> fir^st", "fn first(xs: [int]): int")]
  [InlineData("fn pair[T](a: T, b: T): [T] { [a, b] }\npa^ir(\"a\", \"b\")", "fn pair(a: string, b: string): [string]")]
  [InlineData("fn first[T](xs: [T]): T { xs >> get(0) >> expect(\"empty\") }\nfir^st([])", "fn first[T](xs: [T]): T")]
  [InlineData("fn swap[K, V](m: [K: V]): [V: K] { [:] }\n[1: \"a\"] >> sw^ap",
    "fn swap(m: [int: string]): [string: int]")]
  [InlineData("fn fir^st[T](xs: [T]): T { xs >> get(0) >> expect(\"empty\") }\n[1] >> first", "fn first[T](xs: [T]): T")]
  [InlineData("fn id[T](x: T): T { x }\ni^d -> f", "fn id[T](x: T): T")]
  public void AGenericFunction_ShowsTheTypesOfItsCall(string marked, string detail)
  {
    Assert.Equal($"```fors\n{detail}\n```", HoverMarkdown(HoverAt(marked)));
  }

  [Fact]
  public void AGenericFunctionsCall_KeepsItsDocumentation()
  {
    Assert.Equal("```fors\nfn first(xs: [int]): int\n```\n\nThe first item.",
      HoverMarkdown(HoverAt("# The first item.\nfn first[T](xs: [T]): T { xs >> get(0) >> expect(\"empty\") }\n[1] >> fir^st")));
  }

  // A function shows the comments directly above it, as built-ins do.
  [Fact]
  public void AFunction_ShowsItsDocumentation()
  {
    const string text = "# Doubles a number.\n# Twice as much.\nfn double(n: int): int { n * 2 }\n5 >> dou^ble";

    Assert.Equal(
      "```fors\nfn double(n: int): int\n```\n\nDoubles a number.\nTwice as much.",
      HoverMarkdown(HoverAt(text)));
  }

  [Theory]
  [InlineData("5 -> co^unt", 5, 10)]
  [InlineData("0 -> mut count\ncou^nt + 1", 0, 5)]
  [InlineData("fn dou^ble(n: int): int { n * 2 }", 3, 9)]
  [InlineData("fn double(^n: int): int { n * 2 }", 10, 11)]
  [InlineData("[1, 2] >> for ^x { x }", 14, 15)]
  public void AProgramsOwnNamesRange_IsTheName(string marked, int start, int end)
  {
    var (_, line, _) = Cursor(marked);

    Assert.Equal((line, start, line, end), HoverRange(HoverAt(marked)));
  }

  // Known gap: a type shows the conversion function of the same name.
  [Fact]
  public void ATypeName_ShowsTheFunctionOfTheSameNameForNow()
  {
    Assert.Contains("fn int(text: string): int", HoverMarkdown(HoverAt("fn f(items: [i^nt]) { }")));
  }

  // Completion details for names a use brings in

  [Theory]
  [InlineData("use std.strings.{split}\n", "split")]
  [InlineData("use std.strings.split\n", "split")]
  [InlineData("use std.strings.split -> cut\n", "cut")]
  [InlineData("use std.strings.{split -> cut}\n", "cut")]
  public void AUsedName_HasTheBuiltinsDetails(string text, string label)
  {
    var item = Item(text, label);

    Assert.Equal(FunctionKind, item.GetProperty("kind").GetInt32());
    Assert.Equal("fn split(text: string, separator: string): [string]", Detail(item));
    Assert.StartsWith("Splits the text", Markdown(item));
  }

  [Theory]
  [InlineData("use std.strng.split\n", "split")]
  [InlineData("use std.strings.splitt\n", "splitt")]
  public void AUseOfSomethingUnknown_IsOfferedWithoutDetails(string text, string label)
  {
    var item = Item(text, label);

    Assert.Equal(FunctionKind, item.GetProperty("kind").GetInt32());
    Assert.False(item.TryGetProperty("detail", out _));
  }

  // Go-to-definition: a request, answered with the declarations of the
  // built-in under the cursor (one per shape), the file of a module, or null.

  private static string DefinitionRequest(int line, int character, string uri = Uri) =>
    $$$$"""{"jsonrpc":"2.0","id":11,"method":"textDocument/definition","params":{"textDocument":{"uri":{{{{Json(uri)}}}}},"position":{"line":{{{{line}}}},"character":{{{{character}}}}}}}""";

  private static JsonElement ResultOf(Session session, int id) =>
    session.Responses
      .Single(r => r.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt32() == id)
      .GetProperty("result");

  private static JsonElement DefinitionAt(string marked)
  {
    var (text, line, character) = Cursor(marked);
    return ResultOf(Run(Initialize, DidOpen(text), DefinitionRequest(line, character)), 11);
  }

  private static (string Uri, (int, int, int, int) Range)[] Locations(JsonElement result) =>
    [.. result.EnumerateArray().Select(l => (l.GetProperty("uri").GetString()!, Range(l)))];

  private static (string Uri, (int, int, int, int) Range)[] ExpectedLocations(string? module, string name) =>
  [
    .. Pipeline.Builtins.Single(b => b.Module == module && b.Name == name).Declarations.Select(d =>
      (Fors.LanguageServer.Lsp.DiagnosticsMapper.FileUri(d.File),
        (d.Span.Start.Line - 1, d.Span.Start.Column - 1, d.Span.End.Line - 1, d.Span.End.Column - 1))),
  ];

  [Fact]
  public void Initialize_AdvertisesDefinition()
  {
    var capabilities = Single(Initialize).GetProperty("result").GetProperty("capabilities");

    Assert.True(capabilities.GetProperty("definitionProvider").GetBoolean());
  }

  [Theory]
  [InlineData("x >> std.strings.sp^lit(\",\")")]
  [InlineData("use std.strings\nx >> strings.sp^lit(\",\")")]
  [InlineData("use std.strings -> str\nx >> str.sp^lit(\",\")")]
  [InlineData("use std.strings.{sp^lit}")]
  [InlineData("use std.strings.{split}\nx >> sp^lit(\",\")")]
  [InlineData("use std.strings.split -> cut\nx >> cu^t(\",\")")]
  [InlineData("use std.strings.{sp^lit -> cut}")]
  public void ABuiltin_GoesToItsDeclaration(string marked)
  {
    Assert.Equal(ExpectedLocations("std.strings", "split"), Locations(DefinitionAt(marked)));
  }

  [Fact]
  public void ABuiltinWithSeveralShapes_GoesToEachShape()
  {
    var locations = Locations(DefinitionAt("[1] >> ge^t(0)"));

    Assert.Equal(4, locations.Length);
    Assert.Equal(ExpectedLocations(null, "get"), locations);
  }

  [Fact]
  public void TheLocation_IsTheDeclarationInTheStdFile()
  {
    var (uri, (line, start, _, _)) = Assert.Single(Locations(DefinitionAt("std.math.cl^amp(5, 0, 10)")));
    var path = Fors.LanguageServer.Lsp.DiagnosticsMapper.FilePath(uri)!;

    Assert.Equal("math.fors", Path.GetFileName(path));
    Assert.StartsWith("fn clamp[", File.ReadAllLines(path)[line][start..]);
  }

  [Theory]
  [InlineData("x >> std.str^ings.split", "std.strings")]
  [InlineData("use std.strings\nstr^ings.trim(x)", "std.strings")]
  [InlineData("use std.ma^th", "std.math")]
  public void AModule_GoesToTheStartOfItsFile(string marked, string module)
  {
    var file = Pipeline.Modules.Single(m => m.Path == module).File!;

    Assert.Equal([(Fors.LanguageServer.Lsp.DiagnosticsMapper.FileUri(file), (0, 0, 0, 0))], Locations(DefinitionAt(marked)));
  }

  [Theory]
  [InlineData("x >> s^td.strings.split")]
  [InlineData("fo^o(1)")]
  [InlineData("1 >>^ print")]
  [InlineData("x >> std.strings.tr^imm")]
  [InlineData("^")]
  public void NothingKnown_HasNoDefinition(string marked)
  {
    Assert.Equal(JsonValueKind.Null, DefinitionAt(marked).ValueKind);
  }

  [Theory]
  [InlineData("5 -> count\ncou^nt + 1", 0, 5, 10)]
  [InlineData("5 -> co^unt", 0, 5, 10)]
  [InlineData("0 -> mut n\n1 => ^n", 0, 9, 10)]
  [InlineData("1 -> x\n2 -> x\n^x + 1", 1, 5, 6)]
  [InlineData("fn double(n: int): int { ^n * 2 }", 0, 10, 11)]
  [InlineData("dou^ble(2)\nfn double(n: int): int { n * 2 }", 1, 3, 9)]
  [InlineData("double -> f\nfn double(n: int): int { n * 2 }\n^f(2)", 0, 10, 11)]
  [InlineData("[1, 2] >> for x { ^x }", 0, 14, 15)]
  [InlineData("5 >> then n { ^n * n }", 0, 10, 11)]
  [InlineData("fn f(print: int): int { pri^nt }", 0, 5, 10)]
  [InlineData("1 -> x\nfn f(): int { 2 -> x\n  ^x }", 1, 19, 20)]
  public void AnOwnName_GoesToItsDeclarationInTheSameDocument(string marked, int line, int start, int end)
  {
    Assert.Equal([(Uri, (line, start, line, end))], Locations(DefinitionAt(marked)));
  }

  [Fact]
  public void AnOwnName_AnswersWithTheDocumentsUriAsSent()
  {
    const string uri = "file:///home/fors/my%20day%201.fors";
    var session = Run(Initialize, DidOpen("5 -> count\ncount", uri), DefinitionRequest(1, 2, uri));

    Assert.Equal([(uri, (0, 5, 0, 10))], Locations(ResultOf(session, 11)));
  }

  [Fact]
  public void ANativeCall_StillGoesToTheStdFile()
  {
    Assert.Equal(ExpectedLocations(null, "print"), Locations(DefinitionAt("1 -> x\nx >> pri^nt")));
  }

  [Fact]
  public void AnOwnName_IsFoundInABrokenFile()
  {
    Assert.Equal([(Uri, (0, 5, 0, 10))], Locations(DefinitionAt("5 -> count\n1 + )\ncou^nt")));
  }

  [Theory]
  [InlineData("")]
  [InlineData(""","params":{}""")]
  [InlineData(""","params":[1]""")]
  public void ABrokenDefinitionRequest_IsAnsweredWithNull(string parameters)
  {
    var request = $$"""{"jsonrpc":"2.0","id":11,"method":"textDocument/definition"{{parameters}}}""";

    Assert.Equal(JsonValueKind.Null, ResultOf(Run(Initialize, DidOpen("print"), request), 11).ValueKind);
  }

  [Fact]
  public void AnUnopenedDocument_HasNoDefinition()
  {
    var session = Run(Initialize, DefinitionRequest(0, 0, "file:///home/fors/other.fors"));

    Assert.Equal(JsonValueKind.Null, ResultOf(session, 11).ValueKind);
    Assert.Contains("definition: file:///home/fors/other.fors not opened", session.Log);
  }

  // Signature help: a request, answered with every shape of the built-in
  // whose call the cursor is in and the parameter being typed, or null.

  private static string SignatureHelpRequest(int line, int character, string uri = Uri) =>
    $$$$"""{"jsonrpc":"2.0","id":12,"method":"textDocument/signatureHelp","params":{"textDocument":{"uri":{{{{Json(uri)}}}}},"position":{"line":{{{{line}}}},"character":{{{{character}}}}}}}""";

  private static JsonElement SignatureHelpAt(string marked)
  {
    var (text, line, character) = Cursor(marked);
    return ResultOf(Run(Initialize, DidOpen(text), SignatureHelpRequest(line, character)), 12);
  }

  private static string[] SignatureLabels(JsonElement help) =>
    [.. help.GetProperty("signatures").EnumerateArray().Select(s => s.GetProperty("label").GetString()!)];

  private static int ActiveParameter(JsonElement help) => help.GetProperty("activeParameter").GetInt32();

  // Each parameter's text, cut out of its signature's label by its offsets.
  private static string[] ParameterTexts(JsonElement signature)
  {
    var label = signature.GetProperty("label").GetString()!;
    return
    [
      .. signature.GetProperty("parameters").EnumerateArray().Select(p =>
      {
        var offsets = p.GetProperty("label");
        return label[offsets[0].GetInt32()..offsets[1].GetInt32()];
      }),
    ];
  }

  [Fact]
  public void Initialize_AdvertisesSignatureHelp()
  {
    var options = Single(Initialize).GetProperty("result").GetProperty("capabilities")
      .GetProperty("signatureHelpProvider");

    Assert.Equal(["(", ","], options.GetProperty("triggerCharacters").EnumerateArray().Select(c => c.GetString()));
  }

  [Fact]
  public void SignatureHelp_ShowsTheSignatureAndItsParameters()
  {
    var help = SignatureHelpAt("std.strings.split(^");
    var signature = Assert.Single(help.GetProperty("signatures").EnumerateArray());

    Assert.Equal("fn split(text: string, separator: string): [string]", signature.GetProperty("label").GetString());
    Assert.Equal(["text: string", "separator: string"], ParameterTexts(signature));
    Assert.StartsWith("Splits the text", signature.GetProperty("documentation").GetProperty("value").GetString());
    Assert.Equal(0, help.GetProperty("activeSignature").GetInt32());
    Assert.Equal(0, ActiveParameter(help));
  }

  [Theory]
  [InlineData("std.strings.replace(^", 0)]
  [InlineData("std.strings.replace(5^", 0)]
  [InlineData("std.strings.replace(5,^", 1)]
  [InlineData("std.strings.replace(5, 0, ^", 2)]
  [InlineData("std.strings.replace(5, 0, 10^)", 2)]
  [InlineData("std.strings.replace(r\"a(\\\", ^", 1)]
  [InlineData("std.strings.replace(r\"{,\", ^", 1)]
  [InlineData("std.strings.replace(f(1, 2), ^", 1)]
  [InlineData("std.strings.replace([1, 2, 3], ^", 1)]
  [InlineData("std.strings.replace([1, ^", 0)]
  [InlineData("std.strings.replace(\"a, b\", ^", 1)]
  [InlineData("std.strings.replace(\"a \\\" b\", ^", 1)]
  [InlineData("std.strings.replace(5,\n  0,\n  ^", 2)]
  [InlineData("std.strings.replace(5, # a, b\n  ^", 1)]
  public void TheActiveParameter_CountsTheCommasOfThisCall(string marked, int active)
  {
    var help = SignatureHelpAt(marked);

    Assert.Equal(["fn replace(text: string, old: string, new: string): string"], SignatureLabels(help));
    Assert.Equal(active, ActiveParameter(help));
  }

  // The pipe fills the first parameter.
  [Theory]
  [InlineData("x >> std.strings.split(^", 1)]
  [InlineData("5 >> std.math.clamp(0, ^", 2)]
  [InlineData("x\n  >> std.strings.split(^", 1)]
  public void AfterAPipe_TheFirstParameterIsFilled(string marked, int active)
  {
    Assert.Equal(active, ActiveParameter(SignatureHelpAt(marked)));
  }

  [Theory]
  [InlineData("use std.strings\nx >> strings.split(^")]
  [InlineData("use std.strings -> str\nx >> str.split(^")]
  [InlineData("use std.strings.{split}\nx >> split(^")]
  [InlineData("use std.strings.split -> cut\nx >> cut(^")]
  public void AUsedName_HasSignatureHelp(string marked)
  {
    Assert.Equal(["fn split(text: string, separator: string): [string]"], SignatureLabels(SignatureHelpAt(marked)));
  }

  [Fact]
  public void SeveralShapes_AreEachASignature()
  {
    var help = SignatureHelpAt("get(^");
    var signatures = help.GetProperty("signatures").EnumerateArray().ToList();

    Assert.Equal(
      [
        "fn get[T](items: [T], index: int): T?",
        "fn get(numbers: range, index: int): int?",
        "fn get[K, V](entries: [K: V], key: K): V?",
        "fn get(data: bytes, index: int): int?",
      ],
      SignatureLabels(help));
    Assert.Equal(["entries: [K: V]", "key: K"], ParameterTexts(signatures[2]));
  }

  // With types: each shape shows what the arguments typed so far give its
  // type parameters, and the popup opens at the shape the first argument
  // picks, even before the call is finished.
  [Fact]
  public void APipedMap_OpensAtTheMapShapeWithItsTypes()
  {
    var help = SignatureHelpAt("[\"a\": \"A\"] -> roles\nroles >> get(^)");
    var signatures = help.GetProperty("signatures").EnumerateArray().ToList();

    Assert.Equal(2, help.GetProperty("activeSignature").GetInt32());
    Assert.Equal(1, ActiveParameter(help));
    Assert.Equal("fn get(entries: [string: string], key: string): string?", SignatureLabels(help)[2]);
    Assert.Equal(["entries: [string: string]", "key: string"], ParameterTexts(signatures[2]));
    Assert.StartsWith("Gives the value stored under", signatures[2].GetProperty("documentation").GetProperty("value").GetString());
  }

  [Theory]
  [InlineData("[1, 2] >> get(^", 0, "fn get(items: [int], index: int): int?")]
  [InlineData("(1..3) >> get(^", 1, "fn get(numbers: range, index: int): int?")]
  [InlineData("[\"a\"] >> push(^", 0, "fn push(items: [string], item: string): [string]")]
  [InlineData("push([\"a\"], ^", 0, "fn push(items: [string], item: string): [string]")]
  [InlineData("[] >> push(^", 0, "fn push[T](items: [T], item: T): [T]")]
  [InlineData("[\"a\": 1] -> m\nm >> std.maps.keys(^", 0, "fn keys(entries: [string: int]): [string]")]
  [InlineData("[1] >> get_or(0, ^", 0, "fn get_or(items: [int], index: int, fallback: int): int")]
  [InlineData("5 >> int(^", 1, "fn int(number: int): int")]
  [InlineData("\"5\" >> int(^", 0, "fn int(text: string): int")]
  public void TheActiveShape_IsThePickedOneWithItsTypes(string marked, int active, string label)
  {
    var help = SignatureHelpAt(marked);

    Assert.Equal(active, help.GetProperty("activeSignature").GetInt32());
    Assert.Equal(label, SignatureLabels(help)[active]);
  }

  // A first argument that picks no shape, or none at all, opens at the first.
  [Theory]
  [InlineData("unknown_name >> get(^")]
  [InlineData("get(^")]
  [InlineData("5 >> get(^")]
  public void NoPickedShape_OpensAtTheFirst(string marked)
  {
    Assert.Equal(0, SignatureHelpAt(marked).GetProperty("activeSignature").GetInt32());
  }

  // A call inside an interpolation is code, so it gets help; text and a
  // closed interpolation before it don't count.
  [Theory]
  [InlineData("\"x = {std.strings.split(^", 0)]
  [InlineData("\"a (b, {1}, \" >> std.strings.split(^", 1)]
  [InlineData("\"{1} and {std.strings.split(\"a\", ^", 1)]
  public void ACallInsideAnInterpolation_HasSignatureHelp(string marked, int active)
  {
    var help = SignatureHelpAt(marked);

    Assert.Equal(["fn split(text: string, separator: string): [string]"], SignatureLabels(help));
    Assert.Equal(active, ActiveParameter(help));
  }

  [Fact]
  public void TextOfAnInterpolatedString_HasNoSignatureHelp()
  {
    Assert.Equal(JsonValueKind.Null, SignatureHelpAt("\"{1} (^").ValueKind);
  }

  // The program's own functions: one signature, the declaration as written,
  // with the comments above it.
  [Fact]
  public void AProgramsOwnFunction_HasSignatureHelp()
  {
    var help = SignatureHelpAt("# Doubles a number.\nfn double(n: int): int { n * 2 }\ndouble(^)");
    var signature = Assert.Single(help.GetProperty("signatures").EnumerateArray());

    Assert.Equal("fn double(n: int): int", signature.GetProperty("label").GetString());
    Assert.Equal(["n: int"], ParameterTexts(signature));
    Assert.Equal("Doubles a number.", signature.GetProperty("documentation").GetProperty("value").GetString());
    Assert.Equal(0, ActiveParameter(help));
  }

  [Theory]
  [InlineData("fn add(a: int, b: string): int { a }\n1 >> add(^", 1)]
  [InlineData("fn add(a: int, b: string): int { a }\nadd(1, ^", 1)]
  [InlineData("fn add(a: int, b: string): int { a }\nadd(^", 0)]
  public void AProgramsOwnFunction_HighlightsTheParameterBeingTyped(string marked, int active)
  {
    var help = SignatureHelpAt(marked);

    Assert.Equal(["a: int", "b: string"], ParameterTexts(help.GetProperty("signatures")[0]));
    Assert.Equal(active, ActiveParameter(help));
  }

  [Theory]
  [InlineData("fn first[T](xs: [T]): T { xs >> get(0) >> expect(\"empty\") }\nfirst(^", "fn first[T](xs: [T]): T")]
  [InlineData("fn print(n: int): int { n }\nprint(^", "fn print(n: int): int")]
  [InlineData("fn show(\n  name: string,\n  age: int,\n): none { }\nshow(^", "fn show(\n  name: string,\n  age: int,\n): none")]
  public void AProgramsOwnFunction_ShowsItsDeclarationAsWritten(string marked, string label)
  {
    Assert.Equal([label], SignatureLabels(SignatureHelpAt(marked)));
  }

  // A generic function is written out with what the arguments so far give
  // its type parameters, as a native is.
  [Theory]
  [InlineData("fn first[T](xs: [T]): T { xs >> get(0) >> expect(\"empty\") }\n[\"a\"] >> first(^", "fn first(xs: [string]): string",
    new[] { "xs: [string]" }, 1)]
  [InlineData(
    "fn map[T, U](items: [T], run: fn(T): U): [U] { items >> for item { item >> run } }\n[1] >> map(^",
    "fn map[U](items: [int], run: fn(int): U): [U]", new[] { "items: [int]", "run: fn(int): U" }, 1)]
  [InlineData("fn pair[T](a: T, b: T): [T] { [a, b] }\npair(true, ^", "fn pair(a: bool, b: bool): [bool]",
    new[] { "a: bool", "b: bool" }, 1)]
  public void AGenericFunction_HasTheTypesOfItsArgumentsSoFar(string marked, string label, string[] parameters,
    int active)
  {
    var help = SignatureHelpAt(marked);
    var signature = Assert.Single(help.GetProperty("signatures").EnumerateArray());

    Assert.Equal(label, signature.GetProperty("label").GetString());
    Assert.Equal(parameters, ParameterTexts(signature));
    Assert.Equal(active, ActiveParameter(help));
  }

  // A lambda bound to a name has no declaration to show yet.
  [Fact]
  public void ALambdaInAVariable_HasNoSignatureHelp()
  {
    Assert.Equal(JsonValueKind.Null, SignatureHelpAt("fn(x: int): int { x } -> f\nf(^").ValueKind);
  }

  [Fact]
  public void EveryBuiltin_HasItsParametersInItsLabels()
  {
    foreach (var builtin in Pipeline.Builtins)
    {
      var path = builtin.Module is null ? builtin.Name : $"{builtin.Module}.{builtin.Name}";
      var signatures = SignatureHelpAt($"{path}(^").GetProperty("signatures").EnumerateArray().ToList();

      Assert.Equal(builtin.Declarations.Count, signatures.Count);
      Assert.All(signatures, s => Assert.Equal(builtin.Arity, ParameterTexts(s).Length));
      Assert.All(signatures.SelectMany(ParameterTexts), p => Assert.Contains(": ", p));
    }
  }

  [Theory]
  [InlineData("std.math.clamp(std.strings.split(^", "fn split")]
  [InlineData("std.math.clamp(std.strings.split(x, \",\"), ^", "fn clamp")]
  public void TheInnermostOpenCall_Counts(string marked, string label)
  {
    Assert.StartsWith(label, Assert.Single(SignatureLabels(SignatureHelpAt(marked))));
  }

  [Theory]
  [InlineData("std.math.clamp(5, 0, 10)^")]
  [InlineData("std.math.clamp^(")]
  [InlineData("foo(^")]
  [InlineData("(^")]
  [InlineData("1 + (2^")]
  [InlineData("fn print(^")]
  [InlineData("fn(^")]
  [InlineData("std.strings.(^")]
  [InlineData("print(fn(x: int) { ^")]
  [InlineData("\"print(^")]
  [InlineData("# print(^")]
  [InlineData("^")]
  public void OutsideAKnownCall_ThereIsNoSignatureHelp(string marked)
  {
    Assert.Equal(JsonValueKind.Null, SignatureHelpAt(marked).ValueKind);
  }

  [Theory]
  [InlineData(0, 50, JsonValueKind.Object)]
  [InlineData(5, 0, JsonValueKind.Object)]
  [InlineData(-1, 0, JsonValueKind.Null)]
  [InlineData(0, -1, JsonValueKind.Null)]
  public void APositionOutsideTheText_IsClamped(int line, int character, JsonValueKind expected)
  {
    var session = Run(Initialize, DidOpen("print("), SignatureHelpRequest(line, character));

    Assert.Equal(expected, ResultOf(session, 12).ValueKind);
  }

  [Theory]
  [InlineData("")]
  [InlineData(""","params":{}""")]
  [InlineData(""","params":[1]""")]
  public void ABrokenSignatureHelpRequest_IsAnsweredWithNull(string parameters)
  {
    var request = $$"""{"jsonrpc":"2.0","id":12,"method":"textDocument/signatureHelp"{{parameters}}}""";

    Assert.Equal(JsonValueKind.Null, ResultOf(Run(Initialize, DidOpen("print("), request), 12).ValueKind);
  }

  // Modules of the program's own: real files in a temporary folder, since
  // the server finds them from the document's path.

  private sealed class TempFolder : IDisposable
  {
    public string Path { get; } =
      System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"fors-server-{Guid.NewGuid():N}");

    public TempFolder() => Directory.CreateDirectory(Path);

    public string Write(string name, string text)
    {
      var file = System.IO.Path.Combine(Path, name);
      File.WriteAllText(file, text);
      return file;
    }

    public static string UriOf(string file) => Fors.LanguageServer.Lsp.DiagnosticsMapper.FileUri(file);

    public void Dispose() => Directory.Delete(Path, recursive: true);
  }

  private const string CommonModule = """
    # Doubles a number.
    pub fn double(n: int): int { n * 2 }
    fn helper(): int { 1 }
    3 -> pub limit
    """;

  [Fact]
  public void AnErrorInAModule_IsShownAtTheUse_PointingIntoTheModule()
  {
    using var folder = new TempFolder();
    var common = folder.Write("common.fors", "pub fn f(): int { 1 + \"a\" }\n");
    var main = TempFolder.UriOf(folder.Write("main.fors", "use common\n"));

    var diagnostic = Assert.Single(Diagnostics(Assert.Single(Published(
      Run(Initialize, DidOpen("use common\ncommon.f() >> print\n", main))))));

    Assert.Equal("common.fors has an error: expected int, found string", diagnostic.GetProperty("message").GetString());
    Assert.Equal((0, 4, 0, 10), Range(diagnostic));
    var related = Assert.Single(diagnostic.GetProperty("relatedInformation").EnumerateArray());
    Assert.Equal(TempFolder.UriOf(common), related.GetProperty("location").GetProperty("uri").GetString());
  }

  [Fact]
  public void CompletionAfterPkg_OffersTheFetchedPackages()
  {
    using var folder = new TempFolder();
    folder.Write("fors.project", "Project(name: \"app\")\n");
    folder.Write("fors.lock", "[png]\npath = ../png\n\n[json]\npath = ../json\n");
    var main = TempFolder.UriOf(folder.Write("main.fors", ""));

    var items = CompletionsIn(Run(Initialize, DidOpen("use pkg.", main), CompletionRequest(0, 8, main)));
    var general = CompletionsIn(Run(Initialize, DidOpen("p", main), CompletionRequest(0, 1, main)));

    Assert.Equal(["json", "png"], items.Select(i => i.GetProperty("label").GetString()));
    Assert.Contains(general, i => i.GetProperty("label").GetString() == "pkg");
  }

  [Fact]
  public void CompletionInAPackagesPath_OffersItsNamesAndSubmodules()
  {
    using var folder = new TempFolder();
    Directory.CreateDirectory(System.IO.Path.Combine(folder.Path, "http"));
    Directory.CreateDirectory(System.IO.Path.Combine(folder.Path, "app"));
    folder.Write("http/lib.fors", "pub use client\npub fn version(): string { \"1.0\" }\nfn hidden(): int { 1 }\n");
    folder.Write("http/client.fors", "pub fn get(url: string): string { url }\n");
    folder.Write("app/fors.project", "Project(name: \"app\")\n");
    folder.Write("app/fors.lock", "[http]\npath = ../http\n");
    var main = TempFolder.UriOf(folder.Write("app/main.fors", ""));

    string[] LabelsAt(string text, int line, int character) =>
    [
      .. CompletionsIn(Run(Initialize, DidOpen(text, main), CompletionRequest(line, character, main)))
        .Select(i => i.GetProperty("label").GetString()!).Order(StringComparer.Ordinal)
    ];

    Assert.Equal(["client", "version"], LabelsAt("use pkg.http.", 0, 13));
    Assert.Equal(["get"], LabelsAt("use pkg.http.client.", 0, 20));
    Assert.Equal(["client", "version"], LabelsAt("use pkg.http.{", 0, 14));
    Assert.Contains("get", LabelsAt("use pkg.http\nhttp.client.", 1, 12));
  }

  [Fact]
  public void AnOpenModulesUnsavedText_IsUsed_AndChangingItChecksItsUsersAgain()
  {
    using var folder = new TempFolder();
    var common = TempFolder.UriOf(folder.Write("common.fors", "pub fn f(): int { 1 }\n"));
    var main = TempFolder.UriOf(folder.Write("main.fors", ""));

    var published = Published(Run(
      Initialize,
      DidOpen("use common\ncommon.g() >> print\n", main),
      DidOpen("pub fn g(): int { 2 }\n", common)));

    Assert.Equal([main, common, main], published.Select(p => p.GetProperty("uri").GetString()));
    Assert.Equal([1, 0, 0], published.Select(p => Diagnostics(p).Length));
  }

  // Requests share one analysis until a document opens, changes or closes:
  // a change to a module being edited is seen by the files using it.
  [Fact]
  public void AnAnalysisKept_IsForgottenWhenAnyDocumentChanges()
  {
    using var folder = new TempFolder();
    var common = TempFolder.UriOf(folder.Write("common.fors", CommonModule));
    var main = TempFolder.UriOf(folder.Write("main.fors", ""));
    var second = HoverRequest(1, 13, main).Replace("\"id\":10", "\"id\":11");
    var third = HoverRequest(1, 13, main).Replace("\"id\":10", "\"id\":12");

    var session = Run(Initialize,
      DidOpen("use common\n5 >> common.double >> print\n", main),
      HoverRequest(1, 13, main),
      second,
      DidOpen("# Twice a number.\npub fn double(n: int): int { n + n }\n", common),
      third);

    Assert.Equal("```fors\npub fn double(n: int): int\n```\n\nDoubles a number.", HoverMarkdown(ResultOf(session, 10)));
    Assert.Equal(HoverMarkdown(ResultOf(session, 10)), HoverMarkdown(ResultOf(session, 11)));
    Assert.Equal("```fors\npub fn double(n: int): int\n```\n\nTwice a number.", HoverMarkdown(ResultOf(session, 12)));
  }

  [Fact]
  public void HoverOnAModulesFunction_ShowsItsDeclarationAndDocumentation()
  {
    using var folder = new TempFolder();
    folder.Write("common.fors", CommonModule);
    var main = TempFolder.UriOf(folder.Write("main.fors", ""));

    var hover = HoverIn(Run(Initialize, DidOpen("use common\n5 >> common.double >> print\n", main),
      HoverRequest(1, 13, main)));

    Assert.Equal("```fors\npub fn double(n: int): int\n```\n\nDoubles a number.", HoverMarkdown(hover));
    Assert.Equal((1, 12, 1, 18), HoverRange(hover));
  }

  [Fact]
  public void GoToDefinition_OfAModulesName_OpensTheModule()
  {
    using var folder = new TempFolder();
    var common = folder.Write("common.fors", CommonModule);
    var main = TempFolder.UriOf(folder.Write("main.fors", ""));

    var result = ResultOf(Run(Initialize, DidOpen("use common.limit\nlimit >> print\n", main),
      DefinitionRequest(1, 1, main)), 11);

    Assert.Equal([(TempFolder.UriOf(common), (3, 9, 3, 14))], Locations(result));
  }

  [Fact]
  public void CompletionAfterAModulesName_OffersItsPubNames()
  {
    using var folder = new TempFolder();
    folder.Write("common.fors", CommonModule);
    var main = TempFolder.UriOf(folder.Write("main.fors", ""));

    var items = CompletionsIn(Run(Initialize, DidOpen("use common\ncommon.", main), CompletionRequest(1, 7, main)));

    Assert.Equal(["double", "limit"], items.Select(i => i.GetProperty("label").GetString()).Order());
    var function = items.Single(i => i.GetProperty("label").GetString() == "double");
    Assert.Equal("fn double(n: int): int", function.GetProperty("detail").GetString());
  }

  // A `use` line's names: hover and go-to-definition reach what they bring
  // in from a module of the program's own, and the module's name shows its
  // header.

  private const string ShapesModule = """
    # Shapes and their areas.

    # Doubles a number.
    pub fn double(n: int): int { n * 2 }
    pub struct Point { x: int }
    pub enum Shape { Circle(int), Empty }
    """;

  private static string HoverInModule(string marked)
  {
    using var folder = new TempFolder();
    folder.Write("shapes.fors", ShapesModule);
    var main = TempFolder.UriOf(folder.Write("main.fors", ""));
    var (text, line, character) = Cursor(marked);
    var hover = HoverIn(Run(Initialize, DidOpen(text, main), HoverRequest(line, character, main)));
    return hover.ValueKind == JsonValueKind.Null ? "" : HoverMarkdown(hover);
  }

  [Theory]
  [InlineData("use shapes.{dou^ble, Point}", "pub fn double(n: int): int")]
  [InlineData("use shapes.{double -> tw^ice}", "pub fn double(n: int): int")]
  [InlineData("use shapes.{double, Po^int}", "pub struct Point { x: int }")]
  [InlineData("use shapes.{Point -> ^P}", "pub struct Point { x: int }")]
  [InlineData("use shapes.Sha^pe", "pub enum Shape { Circle(int), Empty }")]
  [InlineData("use shapes.double -> d^d", "pub fn double(n: int): int")]
  public void HoverOnAUsedName_ShowsWhatItBringsIn(string marked, string detail)
  {
    Assert.StartsWith($"```fors\n{detail}\n```", HoverInModule(marked));
  }

  [Theory]
  [InlineData("use sha^pes.{double}")]
  [InlineData("use sha^pes")]
  [InlineData("use shapes\n5 >> sha^pes.double -> x")]
  public void HoverOnAModulesName_ShowsItsHeader(string marked)
  {
    Assert.Equal("```fors\nmodule shapes\n```\n\nShapes and their areas.", HoverInModule(marked));
  }

  [Fact]
  public void GoToDefinition_FromAUseLine_ReachesTheDeclaration_OrTheModule()
  {
    using var folder = new TempFolder();
    var shapes = TempFolder.UriOf(folder.Write("shapes.fors", ShapesModule));
    var main = TempFolder.UriOf(folder.Write("main.fors", ""));
    const string text = "use shapes.{double, Point}\n";

    var toMember = ResultOf(Run(Initialize, DidOpen(text, main), DefinitionRequest(0, 22, main)), 11);
    var toModule = ResultOf(Run(Initialize, DidOpen(text, main), DefinitionRequest(0, 6, main)), 11);

    Assert.Equal([(shapes, (4, 11, 4, 16))], Locations(toMember));
    Assert.Equal([(shapes, (0, 0, 0, 0))], Locations(toModule));
  }

  // A project file: hover, go-to-definition and highlighting know Project
  // and its fields from the standard library's project.fors.

  private const string ProjectUri = "file:///home/fors/calc/fors.project";

  private static string HoverInProject(string marked)
  {
    var (text, line, character) = Cursor(marked);
    var hover = HoverIn(Run(Initialize, DidOpen(text, ProjectUri), HoverRequest(line, character, ProjectUri)));
    return hover.ValueKind == JsonValueKind.Null ? "" : HoverMarkdown(hover);
  }

  [Fact]
  public void HoverOnProject_ShowsTheStructAndItsDocumentation()
  {
    var markdown = HoverInProject("Pro^ject(name: \"calc\")");

    Assert.StartsWith("```fors\nstruct Project {\n", markdown);
    Assert.EndsWith("```\n\nA project: `Project(name: \"aoc_2023\")` in its `fors.project`.", markdown);
  }

  [Theory]
  [InlineData("Project(na^me: \"calc\")", "(field) name: string", "The project's name")]
  [InlineData("Project(name: \"calc\", ma^in: \"x.fors\")", "(field) main: string", "The file `fors run`")]
  public void HoverOnAProjectField_ShowsItsTypeAndDocumentation(string marked, string detail, string documentation)
  {
    var markdown = HoverInProject(marked);

    Assert.StartsWith($"```fors\n{detail}\n```\n", markdown);
    Assert.Contains(documentation, markdown);
  }

  [Theory]
  [InlineData("# A place.\nstruct P {\n  # Across.\n  x: int\n}\nP(x: 1) -> p\np.^x >> print", "(field) x: int", "Across.")]
  [InlineData("# A place.\nstruct P {\n  # Across.\n  x: int\n}\n^P(x: 1) -> p", "struct P {\n  # Across.\n  x: int\n}", "A place.")]
  [InlineData("# A place.\nstruct P { x: int }\nP(x: 1) -> p\np.^x >> print", "(field) x: int", "")]
  public void AStructsAndFieldsComments_AreTheirDocumentation(string marked, string detail, string documentation)
  {
    var code = $"```fors\n{detail}\n```";
    Assert.Equal(documentation == "" ? code : $"{code}\n\n{documentation}", HoverMarkdown(HoverAt(marked)));
  }

  [Fact]
  public void GoToDefinition_OfProject_OpensProjectFors()
  {
    var result = ResultOf(Run(Initialize, DidOpen("Project(name: \"calc\")", ProjectUri),
      DefinitionRequest(0, 2, ProjectUri)), 11);

    var (uri, _) = Assert.Single(Locations(result));
    Assert.Equal(StdUri("project.fors"), uri);
  }

  [Fact]
  public void AProjectFile_IsHighlighted()
  {
    var data = ResultOf(Run(Initialize, DidOpen("Project(name: \"calc\")", ProjectUri), SemanticTokensRequest(ProjectUri)),
      14).GetProperty("data").EnumerateArray().Select(n => n.GetInt32());

    // Project, a library struct; name, a field.
    Assert.Equal([0, 0, 7, 1, 0b010, 0, 8, 4, 6, 0b010], data);
  }

  // Enums: hover shows an enum's declaration and a case's values with the
  // type it gives, with the comments above them; completion offers enums
  // and cases; go-to-definition reaches them, the prelude's Result too.

  private const string ShapeEnum = "enum Shape { Circle(int), Rect(int, int), Empty }\n";

  [Theory]
  [InlineData(ShapeEnum + "Ci^rcle(2) -> c", "(case) Circle(int): Shape")]
  [InlineData(ShapeEnum + "Emp^ty -> c", "(case) Empty: Shape")]
  [InlineData("enum Shape { Ci^rcle(int), Empty }", "(case) Circle(int): Shape")]
  [InlineData(ShapeEnum + "Empty >> match { Re^ct(w, h) { w } _ { 0 } } -> x", "(case) Rect(int, int): Shape")]
  [InlineData(ShapeEnum + "Empty >> match { Rect(^w, h) { w } _ { 0 } } -> x", "(local) w: int")]
  [InlineData("enum Sh^ape { Circle(int), Empty }", "enum Shape { Circle(int), Empty }")]
  [InlineData("O^k(5) -> r", "(case) Ok(int): Result[int, unknown]")]
  public void Hover_DescribesEnumsAndCases(string marked, string detail)
  {
    Assert.StartsWith($"```fors\n{detail}\n```", HoverMarkdown(HoverAt(marked)));
  }

  [Fact]
  public void Hover_ShowsTheCommentsAboveAnEnumAndItsCases()
  {
    const string source = """
      # A shape to draw.
      enum Shape {
        # A circle by its radius.
        Circle(int)
        Empty
      }
      Circle(1) -> c
      Empty -> e
      """;

    Assert.EndsWith("A shape to draw.", HoverMarkdown(HoverAt(source.Replace("enum Shape", "enum Sha^pe"))));
    Assert.EndsWith("A circle by its radius.", HoverMarkdown(HoverAt(source.Replace("Circle(1)", "Circ^le(1)"))));
    Assert.EndsWith("```", HoverMarkdown(HoverAt(source.Replace("Empty ->", "Emp^ty ->"))));
  }

  [Fact]
  public void Hover_OnThePreludesResult_ShowsItsDocumentation()
  {
    Assert.Contains("The value, when it worked.", HoverMarkdown(HoverAt("O^k(5) -> r")));
  }

  [Fact]
  public void Completion_OffersEnumsAndCases()
  {
    var items = Complete(ShapeEnum + "x", 1, 1);

    Assert.Equal(13, KindOf(items, "Shape"));
    Assert.Equal(20, KindOf(items, "Circle"));
    Assert.Equal(20, KindOf(items, "Ok"));
    Assert.Equal("Circle(int): Shape",
      items.Single(i => i.GetProperty("label").GetString() == "Circle").GetProperty("detail").GetString());
  }

  [Fact]
  public void GoToDefinition_ReachesACase()
  {
    var locations = Locations(DefinitionAt(ShapeEnum + "Ci^rcle(2) -> c"));

    Assert.Equal([(Uri, (0, 13, 0, 19))], locations);
  }

  [Fact]
  public void GoToDefinition_ReachesThePreludesResult()
  {
    var (uri, _) = Assert.Single(Locations(DefinitionAt("O^k(5) -> r")));

    Assert.EndsWith("/Std/prelude.fors", uri);
  }

  // Completion offers what belongs where the cursor is: types where a type
  // goes, traits where a trait goes, values (trait functions among them)
  // everywhere else.

  private const string Traits = "trait Show { fn show(value: Self): string }\nstruct Pos { x: int }\n";

  [Theory]
  [InlineData("fn f[T: ^](x: T) {}")]
  [InlineData("fn f[T: Show + ^](x: T) {}")]
  [InlineData("struct Q: ^ { y: int }")]
  [InlineData("struct Q[T]: ^ { y: T }")]
  [InlineData("impl ^ for Pos {}")]
  public void WhereATraitGoes_TraitsAreOffered(string marked)
  {
    var labels = LabelsAt(Traits + marked);

    Assert.Contains("Show", labels);
    Assert.Contains("Ordered", labels);
    Assert.Contains("Number", labels);
    Assert.DoesNotContain("Pos", labels);
    Assert.DoesNotContain("print", labels);
  }

  [Theory]
  [InlineData("1.5 -> f: ^")]
  [InlineData("1.5 -> mut f: ^")]
  [InlineData("fn f(a: ^) {}")]
  [InlineData("fn f(a: int, b: ^) {}")]
  [InlineData("fn f(): ^ {}")]
  [InlineData("fn(a: ^) { a }")]
  [InlineData("struct Q { y: ^ }")]
  [InlineData("struct Q {\n  x: int\n  y: ^\n}")]
  [InlineData("1.5 -> f: [^]")]
  [InlineData("1.5 -> f: [string: ^]")]
  [InlineData("fn f(a: fn(^)) {}")]
  [InlineData("impl Show for ^ {}")]
  public void WhereATypeGoes_TypesAreOffered(string marked)
  {
    var labels = LabelsAt(Traits + marked);

    Assert.Contains("float", labels);
    Assert.Contains("int", labels);
    Assert.Contains("Pos", labels);
    Assert.Contains("Set", labels);
    Assert.DoesNotContain("print", labels);
    Assert.DoesNotContain("Show", labels);
  }

  [Theory]
  [InlineData("fn f[T](a: ^) {}", "T")]
  [InlineData("struct Box[T] { value: ^ }", "T")]
  [InlineData("trait Make { fn make(): ^ }", "Self")]
  public void ATypesOwnParameters_AreOfferedInIt(string marked, string label)
  {
    Assert.Contains(label, LabelsAt(Traits + marked));
  }

  // Named arguments and map values are values.
  [Theory]
  [InlineData("Pos(x: ^)")]
  [InlineData("[\"a\": ^]")]
  public void WhereAValueGoes_ValuesAreOffered(string marked)
  {
    var labels = LabelsAt(Traits + marked);

    Assert.Contains("print", labels);
    Assert.Contains("show", labels);
    Assert.Contains("zero", labels);
    Assert.DoesNotContain("Ordered", labels);
  }

  [Fact]
  public void ATraitsFunction_HasItsSignatureAsDetail()
  {
    Assert.Equal("fn show(value: Self): string", Item(Traits + "sh", "show").GetProperty("detail").GetString());
  }

  [Theory]
  [InlineData("show(^Pos(x: 1))", "fn show(value: Pos): string")]
  [InlineData("show(^", "fn show(value: Self): string")]
  public void SignatureHelp_ForATraitsFunction_UsesTheCallsType(string marked, string label)
  {
    const string impl = "impl Show for Pos { fn show(p: Pos): string { \"p\" } }\n";

    Assert.Equal([label], SignatureLabels(SignatureHelpAt(Traits + impl + marked)));
  }

  // Names a use list already holds, before or after the cursor and renamed
  // or not, aren't offered again; the one being typed is.
  [Theory]
  [InlineData("use std.strings.{trim, split -> cut, ^}", new[] { "trim", "split" }, "words")]
  [InlineData("use std.strings.{^, trim}", new[] { "trim" }, "split")]
  [InlineData("use std.strings.{trim, tr^}", new[] { "trim" }, "trim_end")]
  [InlineData("use std.strings.{tri^m, words}", new[] { "words" }, "trim")]
  public void AUseList_DoesntOfferWhatItHolds(string marked, string[] left, string kept)
  {
    var labels = LabelsAt(marked);

    Assert.All(left, name => Assert.DoesNotContain(name, labels));
    Assert.Contains(kept, labels);
  }

  // A local function is offered with the function icon and its declaration.
  [Fact]
  public void ALocalFunction_IsOfferedAsAFunction()
  {
    var item = CompleteAt("fn f(): int {\n  fn twice(n: int): int { n * 2 }\n  tw^\n}")
      .Single(i => i.GetProperty("label").GetString() == "twice");

    Assert.Equal(3, item.GetProperty("kind").GetInt32());
    Assert.Equal("fn twice(n: int): int", item.GetProperty("detail").GetString());
  }

  // In a group of local functions, the first is offered the later ones too,
  // since it can call them.
  [Fact]
  public void ALocalFunctionsGroup_IsOfferedInsideItsFirstFunction()
  {
    var labels = LabelsAt("fn f(): bool {\n  fn is_even(k: int): bool { is_^ }\n  fn is_odd(k: int): bool { true }\n  "
                          + "is_even(1)\n}");

    Assert.Contains("is_odd", labels);
    Assert.Contains("is_even", labels);
  }

  // A bug in handling one message is logged, a request is answered as an
  // internal error, and the server goes on.
  [Fact]
  public void AFailingRequest_IsAnInternalError_AndTheServerGoesOn()
  {
    var messages = new[] { Initialize, DidOpen("1 -> x"), CompletionRequest(0, 1), HoverRequest(0, 5), Shutdown, Exit };
    var input = new MemoryStream(Encoding.UTF8.GetBytes(string.Concat(messages.Select(Frame))));
    var output = new MemoryStream();
    var server = new Server(new MessageTransport(input, output), new StringWriter())
    {
      BeforeHandling = method =>
      {
        if (method is "textDocument/completion" or "textDocument/didOpen")
        {
          throw new InvalidOperationException("a bug");
        }
      },
    };

    var exitCode = server.Run();

    output.Position = 0;
    var reader = new MessageTransport(output, new MemoryStream());
    var responses = new List<JsonElement>();
    while (reader.Read() is { } response)
    {
      responses.Add(JsonDocument.Parse(response).RootElement.Clone());
    }

    var failed = responses.Single(r => r.TryGetProperty("id", out var id) && id.ToString() == "9");
    Assert.Equal(-32603, ErrorCode(failed));
    Assert.Contains(responses, r => r.TryGetProperty("id", out var id) && id.ToString() == "10");
    Assert.Equal(0, exitCode);
  }

  // Positions and uris no editor sends are answered, not a crash.
  [Fact]
  public void MalformedPositionsAndUris_AreAnswered()
  {
    var session = Run(Initialize, DidOpen("1 -> x"), CompletionRequest(0, -1),
      DidOpen("1 -> y", "file:///%00.fors"), DidOpen("1 -> z", "file:///"),
      """{"jsonrpc":"2.0","id":11,"method":"workspace/symbol","params":{"query":""}}""", Shutdown, Exit);

    Assert.DoesNotContain(session.Responses, r => r.TryGetProperty("error", out _));
    Assert.Equal(0, session.ExitCode);
  }

  [Theory]
  [InlineData("Content-Length: abc\r\n\r\n{}")]
  [InlineData("Content-Length: 2147483647\r\n\r\n{}")]
  [InlineData("no colon here\r\n\r\n")]
  [InlineData("Content-Length: 50\r\n\r\n{\"jsonrpc\"")]
  public void BrokenFraming_EndsTheServerWithOne(string input)
  {
    var server = new Server(new MessageTransport(new MemoryStream(Encoding.UTF8.GetBytes(input)), new MemoryStream()),
      new StringWriter());

    Assert.Equal(1, server.Run());
  }

  // A lone \r doesn't end a comment, so `# a\r# b` is one comment and the
  // documentation lookups never see two on one line.
  [Fact]
  public void TwoCommentsSplitByALoneCarriageReturn_AreOne()
  {
    var hover = HoverAt("enum E {\n  # a\r# b\n  Aa\n}\nA^a -> v\nv >> print\n");

    Assert.Contains("a\r# b", HoverMarkdown(hover));
  }

  [Fact]
  public void AFileNestedTooDeeply_GetsOneErrorAndTheServerGoesOn()
  {
    var text = new string('(', 3000) + "1" + new string(')', 3000) + " >> print\n";
    var session = Run(Initialize, DidOpen(text), HoverRequest(0, 3001), Shutdown, Exit);

    var diagnostics = Published(session).Single().GetProperty("diagnostics");
    Assert.StartsWith("this is nested too deeply", diagnostics.EnumerateArray().Single().GetProperty("message").GetString());
    Assert.Equal(0, session.ExitCode);
  }

  // Every part of the path escaped, a `%` too, which System.Uri left as it
  // was (so `é%41` read back as `éA`).
  [Theory]
  [InlineData("/home/a b/x.fors", "file:///home/a%20b/x.fors")]
  [InlineData("/tmp/od d#x é%41/m.fors", "file:///tmp/od%20d%23x%20%C3%A9%2541/m.fors")]
  [InlineData("/c:/x.fors", "file:///c%3A/x.fors")]
  public void AFilesUri_EscapesEachPart(string path, string uri)
  {
    if (OperatingSystem.IsWindows())
    {
      return;
    }

    Assert.Equal(uri, Fors.LanguageServer.Lsp.DiagnosticsMapper.FileUri(path));
    Assert.Equal(path, Fors.LanguageServer.Lsp.DiagnosticsMapper.FilePath(uri)!);
  }

  // On Windows the drive's colon is escaped too, as VS Code writes it, and
  // reads back as a drive however it is written.
  [Theory]
  [InlineData(@"C:\Users\a b\x%41\x.fors", "file:///C%3A/Users/a%20b/x%2541/x.fors")]
  [InlineData(@"D:\x.fors", "file:///D%3A/x.fors")]
  public void AWindowsFilesUri_EscapesTheDrivesColon(string path, string uri)
  {
    if (!OperatingSystem.IsWindows())
    {
      return;
    }

    Assert.Equal(uri, Fors.LanguageServer.Lsp.DiagnosticsMapper.FileUri(path));
    Assert.Equal(path, Fors.LanguageServer.Lsp.DiagnosticsMapper.FilePath(uri)!);
  }

  [Theory]
  [InlineData("file:///c%3A/Users/x/a.fors", @"c:\Users\x\a.fors")]
  [InlineData("file:///c%3a/Users/x/a.fors", @"c:\Users\x\a.fors")]
  [InlineData("file:///C:/Users/x/a.fors", @"C:\Users\x\a.fors")]
  [InlineData("file:///c%3A/a%2541/b%20x.fors", @"c:\a%41\b x.fors")]
  [InlineData("file://server/share/x.fors", @"\\server\share\x.fors")]
  public void AWindowsFileUri_ReadsAsItsPath(string uri, string path)
  {
    if (!OperatingSystem.IsWindows())
    {
      return;
    }

    Assert.Equal(path, Fors.LanguageServer.Lsp.DiagnosticsMapper.FilePath(uri));
  }

  // VS Code writes a Windows drive in lower case with its colon escaped
  // (`file:///c%3A/…`); the server still finds the document's modules.
  [Fact]
  public void ADocumentOpenedAsVsCodeWritesItsUri_FindsItsModules()
  {
    using var folder = new TempFolder();
    folder.Write("common.fors", "pub fn f(): int { 1 + \"a\" }\n");
    var main = TempFolder.UriOf(folder.Write("main.fors", ""));
    if (OperatingSystem.IsWindows())
    {
      main = main[..8] + char.ToLowerInvariant(main[8]) + main[9..];
    }

    var diagnostic = Assert.Single(Diagnostics(Assert.Single(Published(
      Run(Initialize, DidOpen("use common\ncommon.f() >> print\n", main))))));

    Assert.Equal("common.fors has an error: expected int, found string", diagnostic.GetProperty("message").GetString());
  }

  [Fact]
  public void InAPubUseList_TheModulesNamesAreOffered()
  {
    var labels = CompleteAtEnd("pub use std.strings.{tr").Select(i => i.GetProperty("label").GetString());

    Assert.Contains("trim", labels);
    Assert.DoesNotContain("print", labels);
  }

  // Auto-import: a name of a module the file doesn't use yet is offered,
  // written as the file would (`strings.trim`), adding the `use` it needs.

  private static JsonElement ImportItem(JsonElement[] items, string label, string module) =>
    items.Single(i => IsImport(i) && i.GetProperty("label").GetString() == label
      && i.GetProperty("labelDetails").GetProperty("description").GetString() == module);

  private static string[] AddedText(JsonElement item) =>
    item.TryGetProperty("additionalTextEdits", out var edits)
      ? [.. edits.EnumerateArray().Select(e => e.GetProperty("newText").GetString()!)]
      : [];

  [Fact]
  public void ANameOfAModuleNotUsed_IsWrittenThroughItAndAddsTheUse()
  {
    var item = ImportItem(CompleteAt("\"a\" >> tri^"), "trim", "std.strings");

    Assert.Equal("strings.trim", item.GetProperty("insertText").GetString());
    Assert.Equal(["use std.strings\n\n"], AddedText(item));
    var at = item.GetProperty("additionalTextEdits")[0].GetProperty("range").GetProperty("start");
    Assert.Equal(0, at.GetProperty("line").GetInt32());
  }

  [Fact]
  public void TheUse_GoesBeforeTheFilesFirstUse()
  {
    var item = ImportItem(CompleteAt("# Header.\n\nuse std.math\n\n\"a\" >> tri^"), "trim", "std.strings");

    Assert.Equal(["use std.strings\n"], AddedText(item));
    Assert.Equal(2, item.GetProperty("additionalTextEdits")[0].GetProperty("range").GetProperty("start")
      .GetProperty("line").GetInt32());
  }

  [Fact]
  public void AModuleUsedWhole_IsWrittenThroughItsName()
  {
    var item = ImportItem(CompleteAt("use std.strings -> s\n\"a\" >> tri^"), "trim", "std.strings");

    Assert.Equal("s.trim", item.GetProperty("insertText").GetString());
    Assert.Empty(AddedText(item));
  }

  [Theory]
  [InlineData("use std.strings.{split}\n\"a\" >> tri^", ", trim")]
  [InlineData("use std.strings.{split,}\n\"a\" >> tri^", " trim")]
  public void AModulesList_TakesTheName(string marked, string added)
  {
    var item = ImportItem(CompleteAt(marked), "trim", "std.strings");

    Assert.Equal("trim", item.GetProperty("insertText").GetString());
    Assert.Equal([added], AddedText(item));
  }

  [Fact]
  public void ANameTheFileHas_IsntOfferedToImport()
  {
    Assert.DoesNotContain(CompleteAt("use std.strings.{trim}\ntri^"),
      i => IsImport(i) && i.GetProperty("label").GetString() == "trim");
    Assert.DoesNotContain(CompleteAt("5 -> count\ncou^"),
      i => IsImport(i) && i.GetProperty("label").GetString() == "count");
  }

  [Fact]
  public void TheProjectsOwnModules_AreOfferedToImport()
  {
    using var folder = new TempFolder();
    folder.Write("utils.fors", "pub fn shout(text: string): string { text ++ \"!\" }\nfn hidden(): int { 1 }\n");
    var main = TempFolder.UriOf(folder.Write("main.fors", ""));

    var items = CompletionsIn(Run(Initialize, DidOpen("sh", main), CompletionRequest(0, 2, main)));

    var item = ImportItem(items, "shout", "utils");
    Assert.Equal("utils.shout", item.GetProperty("insertText").GetString());
    Assert.Equal(["use utils\n\n"], AddedText(item));
    Assert.DoesNotContain(items, i => i.GetProperty("label").GetString() == "hidden");
  }

  // After a pipe whose value's type is known: what takes it first.

  private static string[] PipeLabels(string marked) =>
    [.. CompleteAt(marked).OrderBy(i => i.GetProperty("sortText").GetString(), StringComparer.Ordinal)
      .Select(i => i.GetProperty("label").GetString()!)];

  [Fact]
  public void AfterAPipe_OnlyWhatTakesTheValueIsOffered()
  {
    var text = PipeLabels("\"a b\" >> ^");
    Assert.Contains("trim", text);
    Assert.Contains("length", text);
    Assert.DoesNotContain("sort", text);

    var list = PipeLabels("[3, 1] >> ^");
    Assert.Contains("sort", list);
    Assert.Contains("for", list);
    Assert.DoesNotContain("trim", list);
  }

  [Fact]
  public void AfterAPipe_WhatIsMadeForTheValue_ComesBeforeWhatTakesAnything()
  {
    var labels = PipeLabels("[3, 1] >> ^");

    Assert.True(Array.IndexOf(labels, "sort") < Array.IndexOf(labels, "print"));
    Assert.True(Array.IndexOf(labels, "length") < Array.IndexOf(labels, "sort"));
  }

  [Fact]
  public void AfterAPipe_ATraitsFunction_IsOfferedWhereTheTypeHasIt()
  {
    const string withImpl = Traits + "impl Show for Pos { fn show(value: Pos): string { \"p\" } }\n";

    Assert.Contains("show", PipeLabels(withImpl + "Pos(x: 1) >> ^"));
    Assert.DoesNotContain("show", PipeLabels(withImpl + "1 >> ^"));
  }

  [Fact]
  public void AfterAPipe_AValueOfUnknownType_GetsTheGeneralList()
  {
    Assert.Contains("print", LabelsAt("nothing >> ^"));
    Assert.Contains("if", LabelsAt("nothing >> ^").Concat(LabelsAt("i^")));
  }

  // A `use` line offers the modules it can name.

  [Fact]
  public void AUseLine_OffersStdAndTheProjectsModules()
  {
    using var folder = new TempFolder();
    folder.Write("utils.fors", "pub fn f(): int { 1 }\n");
    Directory.CreateDirectory(Path.Combine(folder.Path, "shared"));
    folder.Write("shared/text.fors", "pub fn g(): int { 1 }\n");
    var main = TempFolder.UriOf(folder.Write("main.fors", ""));

    string[] Labels(string text) =>
      [.. CompletionsIn(Run(Initialize, DidOpen(text, main), CompletionRequest(0, text.Length, main)))
        .Select(i => i.GetProperty("label").GetString()!).Order(StringComparer.Ordinal)];

    Assert.Equal(["shared", "std", "utils"], Labels("use "));
    Assert.Equal(["shared", "std", "utils"], Labels("use ut"));
    Assert.Equal(["text"], Labels("use shared."));
  }

  // Making a struct: the fields not named yet.

  [Theory]
  [InlineData("struct P { x: int, y: int = 0 }\nP(^", new[] { "x", "y" })]
  [InlineData("struct P { x: int, y: int = 0 }\nP(x: 1, ^", new[] { "y" })]
  [InlineData("struct P { x: int, y: int = 0 }\nP(y: 2, x^", new[] { "x" })]
  public void MakingAStruct_OffersTheFieldsLeft(string marked, string[] fields)
  {
    var items = CompleteAt(marked);

    Assert.Equal(fields, items.Select(i => i.GetProperty("label").GetString()));
    Assert.All(items, i => Assert.EndsWith(": ", i.GetProperty("insertText").GetString()));
  }

  // Messages waiting behind the one being handled: a request the editor
  // cancelled, or one about how a document looks when a change to it waits,
  // isn't worked out, and a change another change follows isn't checked.

  private static string Cancel(int id) =>
    $$$"""{"jsonrpc":"2.0","method":"$/cancelRequest","params":{"id":{{{id}}}}}""";

  private static JsonElement ResponseTo(Session session, int id) =>
    session.Responses.Single(r => r.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number
      && i.GetInt32() == id);

  [Fact]
  public void ACancelledRequest_IsAnsweredAsCancelled()
  {
    var session = RunReadingAhead(Initialize, DidOpen("1 >> print"), CompletionRequest(0, 3), Cancel(9));

    Assert.Equal(-32800, ResponseTo(session, 9).GetProperty("error").GetProperty("code").GetInt32());
  }

  [Fact]
  public void AViewOfADocumentAChangeWaitsFor_IsOutOfDate()
  {
    var session = RunReadingAhead(Initialize, DidOpen("1 >> print"), CompletionRequest(0, 3), DidChange("2 >> print"));

    Assert.Equal(-32801, ResponseTo(session, 9).GetProperty("error").GetProperty("code").GetInt32());
  }

  [Fact]
  public void AViewOfAnotherDocument_IsAnswered()
  {
    const string other = "file:///home/fors/other.fors";
    var session = RunReadingAhead(Initialize, DidOpen("1 >> print"), DidOpen("2", other), CompletionRequest(0, 3),
      DidChange("3", other));

    Assert.True(ResponseTo(session, 9).TryGetProperty("result", out _));
  }

  [Fact]
  public void AChangeAnotherChangeFollows_IsntChecked()
  {
    var published = Published(RunReadingAhead(Initialize, DidOpen("1"), DidChange("1 + )"), DidChange("1 + 2")));

    Assert.Equal(2, published.Length);
    Assert.Empty(Diagnostics(published[1]));
  }

  // Inside a match, where an arm starts: the patterns not covered yet.

  private const string ArmEnum = "enum S { A(int), B, C(x: int, y: int) }\n";

  [Theory]
  [InlineData("fn f(s: S): int {\n  s >> match {\n    ^\n  }\n}", new[] { "A(_)", "B", "C", "_" })]
  [InlineData("fn f(s: S): int {\n  s >> match {\n    A(n) { n }\n    ^\n  }\n}", new[] { "B", "C", "_" })]
  [InlineData("fn f(s: S): int {\n  s >> match {\n    A(n) { n }\n    B^\n  }\n}", new[] { "B", "C", "_" })]
  [InlineData("fn f(b: bool): int {\n  b >> match { ^ }\n}", new[] { "true", "false", "_" })]
  public void AtAnArmsStart_TheMissingPatternsAreOffered(string marked, string[] patterns)
  {
    var items = CompleteAt(ArmEnum + marked);

    Assert.Equal(patterns, items.Select(i => i.GetProperty("label").GetString()));
    Assert.All(items, i => Assert.Equal(2, i.GetProperty("insertTextFormat").GetInt32()));
  }

  [Fact]
  public void InsideAnArmsBody_TheGeneralListIsOffered()
  {
    Assert.Contains("print", LabelsAt(ArmEnum + "fn f(s: S): int {\n  s >> match {\n    A(n) { ^ }\n  }\n}"));
  }

  // Making a case whose values have names: those not named yet.
  [Fact]
  public void MakingACaseWithNamedValues_OffersThem()
  {
    Assert.Equal(["y"], CompleteAt(ArmEnum + "C(x: 1, ^").Select(i => i.GetProperty("label").GetString()));
  }

  // A module the file doesn't use: its name is offered, and after its dot
  // its names, each adding the use.
  [Fact]
  public void AModulesName_IsOfferedWithItsUse()
  {
    var item = Assert.Single(CompleteAt("5 -> x\nlis^"), i => IsImport(i) && i.GetProperty("label").GetString() == "lists");

    Assert.Equal(["use std.lists\n\n"], AddedText(item));
  }

  [Fact]
  public void AfterAnUnusedModulesDot_ItsNamesAddTheUse()
  {
    var items = CompleteAt("[1] >> lists.^");
    var first = Assert.Single(items, i => i.GetProperty("label").GetString() == "first");

    Assert.False(first.TryGetProperty("insertText", out _));
    Assert.Equal(["use std.lists\n\n"], AddedText(first));
  }

  // Where a type or a trait goes, those of modules the file doesn't use
  // are offered too, adding the use; nothing else of those modules is.
  [Fact]
  public void WhereATypeGoes_TypesOfUnusedModulesAreOffered()
  {
    var items = CompleteAt("fn route(req: Req^): int { 1 }");
    var item = ImportItem(items, "Request", "std.http");

    Assert.Equal("http.Request", item.GetProperty("insertText").GetString());
    Assert.Equal(["use std.http\n\n"], AddedText(item));
    Assert.DoesNotContain(items, i => IsImport(i) && i.GetProperty("label").GetString() == "serve");
  }

  [Fact]
  public void WhereATraitGoes_TraitsOfUnusedModulesAreOffered()
  {
    var items = CompleteAt("struct Home: Js^ {\n  message: string\n}");
    var item = ImportItem(items, "Jsonable", "std.json");

    Assert.Equal("json.Jsonable", item.GetProperty("insertText").GetString());
    Assert.DoesNotContain(items, i => IsImport(i) && i.GetProperty("label").GetString() == "Request");
  }

  [Fact]
  public void AfterAnUnusedModulesDot_WhereATraitGoes_OnlyItsTraits()
  {
    var labels = CompleteAt("struct Home: json.^ {\n  message: string\n}").Select(i => i.GetProperty("label").GetString());

    Assert.Equal(["Jsonable"], labels);
  }

  [Fact]
  public void AVariableNamedLikeAModule_IsntTakenForIt()
  {
    Assert.DoesNotContain(CompleteAt("[1] -> lists\nlists.^"), i => i.GetProperty("label").GetString() == "first");
  }
}

