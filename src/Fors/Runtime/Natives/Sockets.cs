using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Fors.Runtime.Natives;

// std.system's TCP primitives, which std.http is written over in Fors:
// listeners and connections are numbers that never leave the standard
// library. A connection keeps what it read past a delimiter for the next
// read. Each one waits at most Timeout for the other side, so a client that
// stops sending can't hold up a server that handles one request at a time.
// Errors are a Result's (kind, message): in_use, not_allowed, timed_out,
// too_large or other.
internal static class Sockets
{
  private const int Timeout = 10_000;

  private sealed class Connection(Socket socket)
  {
    public readonly Socket Socket = socket;
    public readonly List<byte> Buffer = [];
  }

  private static readonly Dictionary<long, TcpListener> Listeners = [];

  private static readonly Dictionary<long, Connection> Connections = [];

  private static long _next = 1;

  private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    Native("tcp_listen", 2, (_, arguments) =>
    {
      var host = arguments[0].AsString;
      var port = arguments[1].AsInt;
      return Attempt(() =>
      {
        if (port is < 0 or > 65535)
        {
          return Files.Failure("other", $"{port} is not a port");
        }

        var address = IPAddress.TryParse(host, out var parsed)
          ? parsed
          : Dns.GetHostAddresses(host).FirstOrDefault() ?? throw new SocketException((int)SocketError.HostNotFound);
        var listener = new TcpListener(address, (int)port);
        listener.Start();
        var id = _next++;
        Listeners[id] = listener;
        return Results.Ok(Value.Int(id));
      });
    }),

    // The port a listener listens on, which the system picks for port 0.
    Native("tcp_port", 1, (_, arguments) =>
      Value.Int(((IPEndPoint)ListenerOf(arguments[0]).LocalEndpoint).Port)),

    Native("tcp_accept", 1, (_, arguments) =>
    {
      var listener = ListenerOf(arguments[0]);
      return Attempt(() =>
      {
        var socket = listener.AcceptSocket();
        socket.ReceiveTimeout = Timeout;
        socket.SendTimeout = Timeout;
        socket.NoDelay = true;
        var id = _next++;
        Connections[id] = new Connection(socket);
        return Results.Ok(Value.Int(id));
      });
    }),

    // Up to and including the delimiter, none when the connection ends
    // before it; too_large past `limit` bytes.
    Native("tcp_read_until", 3, (_, arguments) =>
    {
      var connection = ConnectionOf(arguments[0]);
      var delimiter = Encoding.UTF8.GetBytes(arguments[1].AsString);
      var limit = arguments[2].AsInt;
      return Attempt(() =>
      {
        var searched = 0;
        while (true)
        {
          var at = IndexOf(connection.Buffer, delimiter, searched);
          if (at >= 0)
          {
            return Results.Ok(Take(connection, at + delimiter.Length));
          }

          if (connection.Buffer.Count >= limit)
          {
            return Files.Failure("too_large", $"more than {limit} bytes before the end");
          }

          searched = Math.Max(0, connection.Buffer.Count - delimiter.Length + 1);
          if (!Receive(connection))
          {
            return Results.Ok(Value.None);
          }
        }
      });
    }),

    // Exactly `count` bytes, none when the connection ends first.
    Native("tcp_read_exact", 2, (_, arguments) =>
    {
      var connection = ConnectionOf(arguments[0]);
      var count = arguments[1].AsInt;
      return Attempt(() =>
      {
        while (connection.Buffer.Count < count)
        {
          if (!Receive(connection))
          {
            return Results.Ok(Value.None);
          }
        }

        return Results.Ok(Take(connection, (int)count));
      });
    }),

    Native("tcp_write", 2, (_, arguments) =>
    {
      var connection = ConnectionOf(arguments[0]);
      var bytes = Encoding.UTF8.GetBytes(arguments[1].AsString);
      return Attempt(() =>
      {
        var sent = 0;
        while (sent < bytes.Length)
        {
          sent += connection.Socket.Send(bytes, sent, bytes.Length - sent, SocketFlags.None);
        }

        return Results.Ok(Value.None);
      });
    }),

    // Closing a connection twice, or one that failed, does nothing.
    Native("tcp_close", 1, (_, arguments) =>
    {
      if (Connections.Remove(arguments[0].AsInt, out var connection))
      {
        try
        {
          connection.Socket.Shutdown(SocketShutdown.Both);
        }
        catch (SocketException)
        {
          // the other side is gone already
        }

        connection.Socket.Close();
      }

      return Value.None;
    }),

    // How many bytes the text takes in UTF-8, for a Content-Length.
    Native("utf8_length", 1, (_, arguments) => Value.Int(Encoding.UTF8.GetByteCount(arguments[0].AsString))),

    // `%XX` as the byte it names, the bytes then read as UTF-8; none when a
    // `%` isn't followed by two hex digits or the bytes aren't UTF-8.
    Native("percent_decode", 1, (_, arguments) =>
    {
      var text = arguments[0].AsString;
      if (!text.Contains('%'))
      {
        return Value.String(text);
      }

      var bytes = new List<byte>();
      var plain = Encoding.UTF8.GetBytes(text);
      for (var i = 0; i < plain.Length; i++)
      {
        if (plain[i] != '%')
        {
          bytes.Add(plain[i]);
          continue;
        }

        if (i + 2 >= plain.Length || !IsHex(plain[i + 1]) || !IsHex(plain[i + 2]))
        {
          return Value.None;
        }

        bytes.Add(Convert.ToByte(Encoding.ASCII.GetString(plain, i + 1, 2), 16));
        i += 2;
      }

      try
      {
        return Value.String(StrictUtf8.GetString([.. bytes]));
      }
      catch (DecoderFallbackException)
      {
        return Value.None;
      }
    }),
  ];

  private static bool IsHex(byte b) => char.IsAsciiHexDigit((char)b);

  private static TcpListener ListenerOf(Value id) =>
    Listeners.TryGetValue(id.AsInt, out var listener)
      ? listener
      : throw new System.Diagnostics.UnreachableException($"no listener {id.AsInt}");

  private static Connection ConnectionOf(Value id) =>
    Connections.TryGetValue(id.AsInt, out var connection)
      ? connection
      : throw new RuntimeError("this connection is closed");

  // Reads more into the connection's buffer; false when it has ended.
  private static bool Receive(Connection connection)
  {
    var chunk = new byte[8192];
    var read = connection.Socket.Receive(chunk);
    connection.Buffer.AddRange(chunk.AsSpan(0, read));
    return read > 0;
  }

  // The first count bytes of the buffer, as text (bytes that aren't UTF-8
  // as U+FFFD), taken out of it.
  private static Value Take(Connection connection, int count)
  {
    var text = Encoding.UTF8.GetString(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(connection.Buffer)[..count]);
    connection.Buffer.RemoveRange(0, count);
    return Value.String(text);
  }

  private static int IndexOf(List<byte> buffer, byte[] delimiter, int from)
  {
    var at = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(buffer)[from..].IndexOf(delimiter);
    return at < 0 ? -1 : from + at;
  }

  private static Value Attempt(Func<Value> action)
  {
    try
    {
      return action();
    }
    catch (SocketException ex)
    {
      var kind = ex.SocketErrorCode switch
      {
        SocketError.AddressAlreadyInUse => "in_use",
        SocketError.AccessDenied => "not_allowed",
        SocketError.TimedOut or SocketError.WouldBlock => "timed_out",
        _ => "other",
      };
      return Files.Failure(kind, ex.Message);
    }
    catch (IOException ex)
    {
      return Files.Failure("other", ex.Message);
    }
  }

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation) =>
    new(name, arity, implementation, Modules.System);
}
