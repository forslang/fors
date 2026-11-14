using System.Text;

namespace Fors.LanguageServer.Protocol;

internal class MessageTransport(Stream input, Stream output)
{
  private const int MaxMessageLength = 256 * 1024 * 1024;

  private readonly Stream _input = input;

  private readonly Stream _output = output;

  public string? Read()
  {
    if (ReadHeader() is not { } contentLength)
    {
      return null;
    }

    var buffer = new byte[contentLength];
    _input.ReadExactly(buffer);
    return Encoding.UTF8.GetString(buffer);
  }

  public void Write(string json)
  {
    var bytes = Encoding.UTF8.GetBytes(json);
    WriteHeader(bytes.Length);
    _output.Write(bytes);
    _output.Flush();
  }

  private int? ReadHeader()
  {
    int? contentLength = null;
    var firstLine = true;
    while (true)
    {
      var line = ReadLine();
      if (line is null)
      {
        if (!firstLine)
        {
          throw new EndOfStreamException();
        }

        return null;
      }

      if (line == string.Empty)
      {
        if (contentLength is null)
        {
          throw new InvalidDataException("Content-Length header is missing.");
        }

        return contentLength;
      }

      var parts = line.Split(':', 2);
      if (parts.Length != 2)
      {
        throw new InvalidDataException($"Invalid header line: {line}");
      }

      if (parts[0].Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
      {
        // A message is a document's text at most; a larger length is a broken
        // header, and allocating it would run out of memory.
        if (!int.TryParse(parts[1].Trim(), out var length) || length < 0 || length > MaxMessageLength)
        {
          throw new InvalidDataException($"Invalid Content-Length value: {parts[1]}");
        }

        contentLength = length;
      }

      firstLine = false;
    }
  }

  private string? ReadLine()
  {
    var buffer = new List<byte>();
    while (true)
    {
      var b = _input.ReadByte();
      if (b == -1)
      {
        return buffer.Count == 0 ? null : throw new EndOfStreamException();
      }

      if (b == '\n')
      {
        break;
      }

      if (b == '\r')
      {
        continue;
      }

      buffer.Add((byte)b);
    }

    return Encoding.UTF8.GetString([.. buffer]);
  }

  private void WriteHeader(int contentLength)
  {
    var bytes = Encoding.UTF8.GetBytes($"Content-Length: {contentLength}\r\n\r\n");
    _output.Write(bytes);
  }
}
