using System.Text;
using Fors.LanguageServer.Protocol;

namespace Fors.Tests;

// The LSP base protocol: each message is a header ending in an empty line,
// with a Content-Length in bytes, then exactly that many bytes of UTF-8.
public class MessageTransportTests
{
  private static MessageTransport Reading(string wire) =>
    new(new MemoryStream(Encoding.UTF8.GetBytes(wire)), new MemoryStream());

  private static MessageTransport Reading(byte[] wire) => new(new MemoryStream(wire), new MemoryStream());

  private static string Written(string json)
  {
    var output = new MemoryStream();
    new MessageTransport(new MemoryStream(), output).Write(json);
    return Encoding.UTF8.GetString(output.ToArray());
  }

  private static int ByteCount(string text) => Encoding.UTF8.GetByteCount(text);

  [Fact]
  public void Read_GivesTheBody()
  {
    var transport = Reading("Content-Length: 8\r\n\r\n{\"id\":1}");

    Assert.Equal("{\"id\":1}", transport.Read());
  }

  [Fact]
  public void Read_OfAnEmptyStream_GivesNull()
  {
    Assert.Null(Reading("").Read());
  }

  [Fact]
  public void Read_ReadsSeveralMessagesInOrder_ThenGivesNull()
  {
    var transport = Reading("Content-Length: 3\r\n\r\n[1]Content-Length: 5\r\n\r\n[2,3]Content-Length: 2\r\n\r\n{}");

    Assert.Equal("[1]", transport.Read());
    Assert.Equal("[2,3]", transport.Read());
    Assert.Equal("{}", transport.Read());
    Assert.Null(transport.Read());
    Assert.Null(transport.Read());
  }

  // The length counts bytes, not characters: é is 2 bytes, 👋 is 4 (and
  // 2 chars), and each of 日本 is 3.
  [Theory]
  [InlineData("\"é\"")]
  [InlineData("\"👋\"")]
  [InlineData("\"日本\"")]
  [InlineData("{\"text\":\"räksmörgås 👋 日本\"}")]
  public void Read_CountsBytesNotCharacters(string body)
  {
    var transport = Reading($"Content-Length: {ByteCount(body)}\r\n\r\n{body}Content-Length: 2\r\n\r\n{{}}");

    Assert.Equal(body, transport.Read());
    Assert.Equal("{}", transport.Read());
  }

  [Fact]
  public void Read_OfAnEmptyBody_GivesAnEmptyString()
  {
    var transport = Reading("Content-Length: 0\r\n\r\nContent-Length: 2\r\n\r\n{}");

    Assert.Equal("", transport.Read());
    Assert.Equal("{}", transport.Read());
  }

  [Theory]
  [InlineData("Content-Length: 2\r\nContent-Type: application/vscode-jsonrpc; charset=utf-8\r\n\r\n")]
  [InlineData("Content-Type: application/vscode-jsonrpc; charset=utf-8\r\nContent-Length: 2\r\n\r\n")]
  [InlineData("X-Unknown: 7\r\nContent-Length: 2\r\nAnother: x:y:z\r\n\r\n")]
  public void Read_IgnoresOtherHeaders(string header)
  {
    Assert.Equal("{}", Reading(header + "{}").Read());
  }

  // Header names are case-insensitive, and spaces around the value don't
  // matter.
  [Theory]
  [InlineData("content-length: 2")]
  [InlineData("CONTENT-LENGTH: 2")]
  [InlineData("Content-Length:2")]
  [InlineData("Content-Length:    2   ")]
  public void Read_AcceptsTheHeaderInAnySpelling(string line)
  {
    Assert.Equal("{}", Reading(line + "\r\n\r\n{}").Read());
  }

  // The spec requires \r\n, but a bare \n is accepted too.
  [Fact]
  public void Read_AcceptsLinesEndingInABareNewline()
  {
    Assert.Equal("{}", Reading("Content-Length: 2\n\n{}").Read());
  }

  // Only the header is read line by line, so line breaks in the body are
  // just part of it.
  [Fact]
  public void Read_KeepsLineBreaksInTheBody()
  {
    const string body = "{\r\n\"a\":\n1}";

    Assert.Equal(body, Reading($"Content-Length: {ByteCount(body)}\r\n\r\n{body}").Read());
  }

  // When a header line repeats, the last one counts.
  [Fact]
  public void Read_WithTwoLengths_UsesTheLast()
  {
    Assert.Equal("{}", Reading("Content-Length: 99\r\nContent-Length: 2\r\n\r\n{}").Read());
  }

  [Theory]
  [InlineData("Content-Length: 2")]
  [InlineData("Content-Length: 2\r\n")]
  [InlineData("Content-Length: 2\r\nContent-Type: x")]
  [InlineData("Content-Len")]
  public void Read_OfACutOffHeader_Throws(string wire)
  {
    Assert.Throws<EndOfStreamException>(() => Reading(wire).Read());
  }

  [Theory]
  [InlineData("Content-Length: 5\r\n\r\n")]
  [InlineData("Content-Length: 5\r\n\r\n{\"a\"")]
  public void Read_OfACutOffBody_Throws(string wire)
  {
    Assert.Throws<EndOfStreamException>(() => Reading(wire).Read());
  }

  // A body cut off inside a multi-byte character: 👋 is 4 bytes, and only 2
  // of them arrive.
  [Fact]
  public void Read_OfABodyCutOffInsideACharacter_Throws()
  {
    var wire = Encoding.UTF8.GetBytes("Content-Length: 4\r\n\r\n👋")[..^2];

    Assert.Throws<EndOfStreamException>(() => Reading(wire).Read());
  }

  [Fact]
  public void Read_AfterAMessage_ThenACutOff_GivesTheMessageThenThrows()
  {
    var transport = Reading("Content-Length: 2\r\n\r\n{}Content-Length: 9\r\n\r\n{");

    Assert.Equal("{}", transport.Read());
    Assert.Throws<EndOfStreamException>(() => transport.Read());
  }

  [Theory]
  [InlineData("\r\n{}")]
  [InlineData("Content-Type: x\r\n\r\n{}")]
  public void Read_WithoutALength_Throws(string wire)
  {
    Assert.Throws<InvalidDataException>(() => Reading(wire).Read());
  }

  [Theory]
  [InlineData("Content-Length: two")]
  [InlineData("Content-Length: -1")]
  [InlineData("Content-Length: ")]
  [InlineData("Content-Length: 2.5")]
  [InlineData("Content-Length: 99999999999")]
  public void Read_WithABadLength_Throws(string line)
  {
    Assert.Throws<InvalidDataException>(() => Reading(line + "\r\n\r\n{}").Read());
  }

  [Theory]
  [InlineData("Content-Length 2\r\n\r\n{}")]
  [InlineData("Content-Length: 2\r\njunk\r\n\r\n{}")]
  public void Read_OfAHeaderLineWithoutAColon_Throws(string wire)
  {
    Assert.Throws<InvalidDataException>(() => Reading(wire).Read());
  }

  [Fact]
  public void Write_PutsTheHeaderBeforeTheBody()
  {
    Assert.Equal("Content-Length: 8\r\n\r\n{\"id\":1}", Written("{\"id\":1}"));
  }

  [Theory]
  [InlineData("\"é\"", 4)]
  [InlineData("\"👋\"", 6)]
  [InlineData("\"日本\"", 8)]
  [InlineData("", 0)]
  public void Write_CountsBytesNotCharacters(string json, int bytes)
  {
    Assert.Equal($"Content-Length: {bytes}\r\n\r\n{json}", Written(json));
  }

  // Each Write is one whole message, so the client can read them one by one.
  [Fact]
  public void Write_TwiceGivesTwoMessages()
  {
    var output = new MemoryStream();
    var transport = new MessageTransport(new MemoryStream(), output);

    transport.Write("[1]");
    transport.Write("\"é\"");

    Assert.Equal("Content-Length: 3\r\n\r\n[1]Content-Length: 4\r\n\r\n\"é\"", Encoding.UTF8.GetString(output.ToArray()));
  }

  // Stdout is buffered: without a flush the client would wait for a reply
  // still sitting in the buffer.
  [Fact]
  public void Write_FlushesAfterTheWholeMessage()
  {
    var output = new FlushRecordingStream();

    new MessageTransport(new MemoryStream(), output).Write("{}");

    Assert.Equal([Encoding.UTF8.GetByteCount("Content-Length: 2\r\n\r\n{}")], output.LengthsAtFlush);
  }

  // What Write produces, Read reads back, for several messages in a row.
  [Fact]
  public void WhatIsWritten_ReadsBack()
  {
    string[] messages = ["{}", "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\"}", "\"räksmörgås 👋\"", ""];
    var wire = new MemoryStream();
    var writer = new MessageTransport(new MemoryStream(), wire);
    foreach (var message in messages)
    {
      writer.Write(message);
    }

    var reader = Reading(wire.ToArray());

    foreach (var message in messages)
    {
      Assert.Equal(message, reader.Read());
    }

    Assert.Null(reader.Read());
  }

  // A MemoryStream that remembers its length at every Flush.
  private sealed class FlushRecordingStream : MemoryStream
  {
    public List<long> LengthsAtFlush { get; } = [];

    public override void Flush()
    {
      LengthsAtFlush.Add(Length);
      base.Flush();
    }
  }
}
