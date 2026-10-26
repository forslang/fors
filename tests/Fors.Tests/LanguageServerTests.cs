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

  private sealed record Session(int ExitCode, JsonElement[] Responses, string Log);

  private static string Frame(string json) => $"Content-Length: {Encoding.UTF8.GetByteCount(json)}\r\n\r\n{json}";

  private static Session Run(params string[] messages)
  {
    var input = new MemoryStream(Encoding.UTF8.GetBytes(string.Concat(messages.Select(Frame))));
    var output = new MemoryStream();
    var log = new StringWriter();

    var exitCode = new Server(new MessageTransport(input, output), log).Run();

    output.Position = 0;
    var reader = new MessageTransport(output, new MemoryStream());
    var responses = new List<JsonElement>();
    while (reader.Read() is { } response)
    {
      responses.Add(JsonDocument.Parse(response).RootElement.Clone());
    }

    return new Session(exitCode, [.. responses], log.ToString());
  }

  private static JsonElement Single(params string[] messages) => Assert.Single(Run(messages).Responses);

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
  public void EveryResponse_StartsWithTheJsonRpcVersion(string message)
  {
    var first = Single(message).EnumerateObject().First();

    Assert.Equal("jsonrpc", first.Name);
    Assert.Equal("2.0", first.Value.GetString());
  }

  // JSON-RPC ids may be numbers or strings and must come back exactly as
  // they were sent.
  [Theory]
  [InlineData("0")]
  [InlineData("7")]
  [InlineData("-3")]
  [InlineData("2147483648")]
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
    var response = Single(Shutdown);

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
  [InlineData("textDocument/hover")]
  [InlineData("exit")]
  [InlineData("Initialize")]
  [InlineData("")]
  public void AnUnknownRequest_IsMethodNotFound(string method)
  {
    var response = Single($$"""{"jsonrpc":"2.0","id":4,"method":"{{method}}"}""");

    Assert.Equal(4, response.GetProperty("id").GetInt32());
    Assert.Equal(-32601, ErrorCode(response));
    Assert.False(response.TryGetProperty("result", out _));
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
  public void EveryMessage_IsLogged()
  {
    var log = Run(Initialize, "not json", Exit).Log;

    Assert.Contains(Initialize, log);
    Assert.Contains("not json", log);
    Assert.Contains(Exit, log);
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
}
