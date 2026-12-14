using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;

namespace Fors.Runtime.Natives;

// std.system's TCP primitives, which std.http is written over in Fors:
// listeners and connections are numbers that never leave the standard
// library. A connection keeps what it read past a delimiter for the next
// read. One a server accepts waits at most Timeout for the other side, so a
// client that stops sending can't hold up a server that handles one request
// at a time; one a client opens waits ClientTimeout, and may be TLS (an
// SslStream), read and written as any other. Errors are a Result's (kind,
// message): in_use, not_allowed, not_found, refused, timed_out, tls,
// too_large or other.
internal static class Sockets
{
  private const int Timeout = 10_000;

  private const int ClientTimeout = 30_000;

  // Read and written through its stream: the socket's, or TLS over it.
  private sealed class Connection(Socket socket, Stream stream)
  {
    public readonly Socket Socket = socket;
    public readonly Stream Stream = stream;
    public readonly List<byte> Buffer = [];
  }

  // Concurrent, since tasks use sockets outside the turn (see Outside).
  private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, TcpListener> Listeners = [];

  private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, Connection> Connections = [];

  private static long _next = 1;

  // Idle client connections by key (`https://host:port`), oldest first,
  // with when each was parked.
  private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<(long Id, long Since)>>
    Parked = [];

  private const int MaxParked = 8;

  // Stopping on SIGTERM and SIGINT while serving, as the native runtime does
  // (see runtime/src/stop.rs): accepts fail with the kind `stopping`, the
  // connections the listeners accepted can't be read any more (one waiting
  // for its next request ends, one in the middle of a request finishes), and
  // http.serve returns. A second signal, or Drain passing, ends the process.
  private static volatile bool _stopping;

  private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, Socket> Served = [];

  private static readonly TimeSpan Drain = TimeSpan.FromSeconds(10);

  private static readonly Lock SignalsLock = new();

  private static List<PosixSignalRegistration>? _signals;

  private static bool _signaled;

  // Listens for the stop signals, once, when the program first listens.
  private static void WatchSignals()
  {
    lock (SignalsLock)
    {
      if (_signals is not null || OperatingSystem.IsBrowser() || OperatingSystem.IsWasi())
      {
        return;
      }

      _signals = [PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal),
        PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal)];
    }
  }

  private static void OnSignal(PosixSignalContext context)
  {
    var code = 128 + (context.Signal == PosixSignal.SIGINT ? 2 : 15);
    lock (SignalsLock)
    {
      if (_signaled || Listeners.IsEmpty)
      {
        Environment.Exit(code);
      }

      _signaled = true;
    }

    context.Cancel = true;
    _stopping = true;
    foreach (var listener in Listeners.Values)
    {
      listener.Stop();
    }

    foreach (var socket in Served.Values)
    {
      ShutReading(socket);
    }

    new Thread(() =>
    {
      Thread.Sleep(Drain);
      Environment.Exit(code);
    }) { IsBackground = true }.Start();
  }

  private static void ShutReading(Socket socket)
  {
    try
    {
      socket.Shutdown(SocketShutdown.Receive);
    }
    catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
    {
      // closed already
    }
  }

  private const long ParkedFor = 30_000;

  private static void Close(long id)
  {
    if (Listeners.TryRemove(id, out var listener))
    {
      listener.Stop();
      return;
    }

    Served.TryRemove(id, out _);
    if (Connections.TryRemove(id, out var connection))
    {
      try
      {
        connection.Socket.Shutdown(SocketShutdown.Both);
      }
      catch (SocketException)
      {
        // the other side is gone already
      }

      connection.Stream.Dispose();
      connection.Socket.Close();
    }
  }

  // Whether an idle connection can take a request: nothing left unread, and
  // the socket neither closed by the other side nor holding anything sent.
  private static bool IsQuiet(Connection connection)
  {
    try
    {
      return connection.Buffer.Count == 0 && !connection.Socket.Poll(0, SelectMode.SelectRead);
    }
    catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
    {
      return false;
    }
  }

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
        var id = Interlocked.Increment(ref _next) - 1;
        Listeners[id] = listener;
        WatchSignals();
        return Results.Ok(Value.Int(id));
      });
    }),

    // The port a listener listens on, which the system picks for port 0.
    Native("tcp_port", 1, (_, arguments) =>
      Value.Int(((IPEndPoint)ListenerOf(arguments[0]).LocalEndpoint).Port)),

    // The address of the connection's other end, "" when it isn't known.
    Native("tcp_peer", 1, (_, arguments) =>
    {
      var socket = Served.TryGetValue(arguments[0].AsInt, out var served) ? served
        : Connections.TryGetValue(arguments[0].AsInt, out var connection) ? connection.Socket : null;
      var address = (socket?.RemoteEndPoint as IPEndPoint)?.Address;
      if (address is { IsIPv4MappedToIPv6: true })
      {
        address = address.MapToIPv4();
      }

      return Value.String(address?.ToString() ?? "");
    }),

    Native("tcp_accept", 1, SystemCalls.Outside((_, arguments) =>
    {
      var listener = ListenerOf(arguments[0]);
      return Attempt(() =>
      {
        if (_stopping)
        {
          return Files.Failure("stopping", "the program is stopping");
        }

        Socket socket;
        try
        {
          socket = listener.AcceptSocket();
        }
        catch (Exception exception) when (_stopping && exception is SocketException or ObjectDisposedException
                                            or InvalidOperationException)
        {
          return Files.Failure("stopping", "the program is stopping");
        }

        socket.ReceiveTimeout = Timeout;
        socket.SendTimeout = Timeout;
        socket.NoDelay = true;
        var id = Interlocked.Increment(ref _next) - 1;
        Connections[id] = new Connection(socket, new NetworkStream(socket, ownsSocket: false));
        Served[id] = socket;
        // a stop that came while this one was being accepted
        if (_stopping)
        {
          ShutReading(socket);
        }

        return Results.Ok(Value.Int(id));
      });
    })),

    // A client's connection, plain or TLS (its handshake done here, so a
    // certificate that isn't trusted fails now).
    Native("tcp_connect", 2, SystemCalls.Outside((_, arguments) => Connect(arguments[0].AsString, arguments[1].AsInt, secure: false))),

    Native("tls_connect", 2, SystemCalls.Outside((_, arguments) => Connect(arguments[0].AsString, arguments[1].AsInt, secure: true))),

    // Everything the connection sends until it ends.
    Native("tcp_read_all", 1, SystemCalls.Outside((_, arguments) =>
    {
      var connection = ConnectionOf(arguments[0]);
      return Attempt(() =>
      {
        while (Receive(connection))
        {
        }

        var taken = connection.Buffer.ToArray();
        connection.Buffer.Clear();
        return Results.Ok(Value.Bytes(taken));
      });
    })),

    // Up to and including the delimiter, none when the connection ends
    // before it; too_large past `limit` bytes.
    Native("tcp_read_until", 3, SystemCalls.Outside((_, arguments) =>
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
    })),

    // Exactly `count` bytes, as they are, none when the connection ends
    // first.
    Native("tcp_read_exact", 2, SystemCalls.Outside((_, arguments) =>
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

        var taken = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(connection.Buffer)[..(int)count].ToArray();
        connection.Buffer.RemoveRange(0, (int)count);
        return Results.Ok(Value.Bytes(taken));
      });
    })),

    Native("tcp_write", 2, SystemCalls.Outside((_, arguments) =>
    {
      var connection = ConnectionOf(arguments[0]);
      var bytes = arguments[1].AsBytes.ToArray();
      return Attempt(() =>
      {
        connection.Stream.Write(bytes);
        connection.Stream.Flush();
        return Results.Ok(Value.None);
      });
    })),

    // Closes a connection, or a listener; closing one twice, or one that
    // failed, does nothing.
    Native("tcp_close", 1, (_, arguments) =>
    {
      Close(arguments[0].AsInt);
      return Value.None;
    }),

    // Whether a stop signal arrived while the program was serving.
    Native("stopping", 0, (_, _) => Value.Bool(_stopping)),

    // Whether reading the connection would return without waiting: bytes
    // are buffered or have arrived, or the other side has closed it (a
    // closed connection is pending too).
    Native("tcp_pending", 1, (_, arguments) =>
    {
      if (!Connections.TryGetValue(arguments[0].AsInt, out var connection) || connection.Buffer.Count > 0)
      {
        return Value.Bool(true);
      }

      try
      {
        return Value.Bool(connection.Socket.Available > 0 || connection.Socket.Poll(0, SelectMode.SelectRead));
      }
      catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
      {
        return Value.Bool(true);
      }
    }),

    // How long the connection's reads and writes wait from now on, in
    // milliseconds, 0 for no limit (as .NET takes it); one that is closed
    // is left alone.
    Native("tcp_set_timeout", 2, (_, arguments) =>
    {
      if (Connections.TryGetValue(arguments[0].AsInt, out var connection))
      {
        var milliseconds = (int)Math.Clamp(arguments[1].AsInt, 0, int.MaxValue);
        connection.Socket.ReceiveTimeout = milliseconds;
        connection.Socket.SendTimeout = milliseconds;
      }

      return Value.None;
    }),

    // A client's connection left open for the next call to the same host
    // (see std.http's exchange): parked under its key, at most 8 a key.
    Native("tcp_park", 2, (_, arguments) =>
    {
      var id = arguments[0].AsInt;
      var key = arguments[1].AsString;
      if (!Connections.TryGetValue(id, out var connection) || connection.Buffer.Count > 0)
      {
        Close(id);
        return Value.None;
      }

      var parked = Parked.GetOrAdd(key, _ => []);
      lock (parked)
      {
        parked.Add((id, Environment.TickCount64));
        while (parked.Count > MaxParked)
        {
          Close(parked[0].Id);
          parked.RemoveAt(0);
        }
      }

      return Value.None;
    }),

    // The most recently parked connection under the key that is still open
    // and quiet; the others are closed on the way.
    Native("tcp_unpark", 1, (_, arguments) =>
    {
      if (!Parked.TryGetValue(arguments[0].AsString, out var parked))
      {
        return Value.None;
      }

      lock (parked)
      {
        while (parked.Count > 0)
        {
          var (id, since) = parked[^1];
          parked.RemoveAt(parked.Count - 1);
          if (Environment.TickCount64 - since <= ParkedFor && Connections.TryGetValue(id, out var connection)
                                                            && IsQuiet(connection))
          {
            return Value.Int(id);
          }

          Close(id);
        }
      }

      return Value.None;
    }),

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

  private static Value Connect(string host, long port, bool secure)
  {
    if (port is < 0 or > 65535)
    {
      return Files.Failure("other", $"{port} is not a port");
    }

    return Attempt(() =>
    {
      IPAddress[] addresses;
      try
      {
        addresses = Dns.GetHostAddresses(host);
      }
      catch (SocketException)
      {
        return Files.Failure("not_found", host);
      }

      var client = new TcpClient();
      var connecting = client.ConnectAsync(addresses, (int)port);
      if (!connecting.Wait(ClientTimeout))
      {
        client.Dispose();
        return Files.Failure("timed_out", $"{host}:{port}");
      }

      var socket = client.Client;
      socket.ReceiveTimeout = ClientTimeout;
      socket.SendTimeout = ClientTimeout;
      socket.NoDelay = true;
      Stream stream = client.GetStream();
      if (secure)
      {
        var tls = new SslStream(stream, leaveInnerStreamOpen: false);
        try
        {
          tls.AuthenticateAsClient(host);
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException)
        {
          // a handshake the server ends is a TLS failure too, as natively
          tls.Dispose();
          return Files.Failure("tls", ex.Message);
        }

        stream = tls;
      }

      var id = Interlocked.Increment(ref _next) - 1;
      Connections[id] = new Connection(socket, stream);
      return Results.Ok(Value.Int(id));
    });
  }

  // Reads more into the connection's buffer; false when it has ended.
  private static bool Receive(Connection connection)
  {
    var chunk = new byte[8192];
    var read = connection.Stream.Read(chunk);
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
    catch (AggregateException ex) when (ex.InnerException is SocketException socket)
    {
      return SocketFailure(socket);
    }
    catch (SocketException ex)
    {
      return SocketFailure(ex);
    }
    catch (AuthenticationException ex)
    {
      return Files.Failure("tls", ex.Message);
    }
    catch (IOException ex) when (ex.InnerException is SocketException socket)
    {
      return SocketFailure(socket);
    }
    catch (IOException ex)
    {
      return Files.Failure("other", ex.Message);
    }
  }

  private static Value SocketFailure(SocketException ex)
  {
    var kind = ex.SocketErrorCode switch
    {
      SocketError.AddressAlreadyInUse => "in_use",
      SocketError.AccessDenied => "not_allowed",
      SocketError.ConnectionRefused => "refused",
      SocketError.HostNotFound or SocketError.NoData => "not_found",
      SocketError.TimedOut or SocketError.WouldBlock => "timed_out",
      _ => "other",
    };
    return Files.Failure(kind, ex.Message);
  }

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation) =>
    new(name, arity, implementation, Modules.System);
}
