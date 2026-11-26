using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Fors.Tests;

// std.http's client, against a small server here that answers by path: a
// body by Content-Length, by chunks or until the connection closes, a 404,
// redirects, and an echo of what was sent. On the VM and natively.
public class HttpClientTests : IDisposable
{
  private readonly string _folder = Directory.CreateTempSubdirectory("fors-client-").FullName;
  private readonly TcpListener _server = new(IPAddress.Loopback, 0);
  private readonly Thread _serving;

  public HttpClientTests()
  {
    _server.Start();
    _serving = new Thread(Serve) { IsBackground = true };
    _serving.Start();
  }

  public void Dispose()
  {
    _server.Stop();
    Directory.Delete(_folder, recursive: true);
    GC.SuppressFinalize(this);
  }

  private int Port => ((IPEndPoint)_server.LocalEndpoint).Port;

  private void Serve()
  {
    while (true)
    {
      TcpClient client;
      try
      {
        client = _server.AcceptTcpClient();
      }
      catch (SocketException)
      {
        return;
      }
      catch (ObjectDisposedException)
      {
        return;
      }
      catch (InvalidOperationException)
      {
        // stopped between one answer and the next accept
        return;
      }

      using (client)
      {
        try
        {
          Answer(client.GetStream());
        }
        catch (IOException)
        {
          // a client that went away
        }
      }
    }
  }

  private static void Answer(NetworkStream stream)
  {
    // the head, byte by byte up to the blank line
    var head = new List<byte>();
    while (head.Count < 4 || !head[^4..].SequenceEqual("\r\n\r\n"u8.ToArray()))
    {
      var b = stream.ReadByte();
      if (b < 0 || (head.Count == 0 && b == 0x16))
      {
        // the end, or a TLS handshake this server doesn't speak
        return;
      }

      head.Add((byte)b);
    }

    var lines = Encoding.UTF8.GetString([.. head]).Split("\r\n");
    var parts = lines[0].Split(' ');
    var (method, target) = (parts[0], parts[1]);
    var headers = lines.Skip(1).Where(l => l.Contains(':'))
      .ToDictionary(l => l[..l.IndexOf(':')].ToLowerInvariant(), l => l[(l.IndexOf(':') + 1)..].Trim());
    var body = Array.Empty<byte>();
    if (headers.TryGetValue("content-length", out var length) && int.Parse(length) > 0)
    {
      body = new byte[int.Parse(length)];
      stream.ReadExactly(body);
    }

    void Write(string text) => stream.Write(Encoding.UTF8.GetBytes(text));

    switch (target)
    {
      case "/plain":
        Write("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 6\r\n\r\nhéllo");
        break;
      case "/chunked":
        Write("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n4\r\nabcd\r\nA;ext=1\r\n0123456789\r\n0\r\nX-Trailer: t\r\n\r\n");
        break;
      case "/until-close":
        Write("HTTP/1.1 200 OK\r\n\r\nall of it");
        break;
      case "/missing":
        Write("HTTP/1.1 404 Not Found\r\nContent-Length: 4\r\n\r\nnope");
        break;
      case "/see-other":
        Write("HTTP/1.1 303 See Other\r\nLocation: /plain\r\nContent-Length: 0\r\n\r\n");
        break;
      case "/keep":
        Write("HTTP/1.1 307 Temporary Redirect\r\nLocation: /echo\r\nContent-Length: 0\r\n\r\n");
        break;
      case "/loop":
        Write("HTTP/1.1 302 Found\r\nLocation: /loop\r\nContent-Length: 0\r\n\r\n");
        break;
      case "/garbage":
        Write("NOT HTTP AT ALL\r\n\r\n");
        break;
      default:
        var echoed = $"{method} {target} host={headers.GetValueOrDefault("host")} " +
                     $"agent={headers.GetValueOrDefault("user-agent")} type={headers.GetValueOrDefault("content-type")} " +
                     $"x={headers.GetValueOrDefault("x-thing")} body={Encoding.UTF8.GetString(body)}";
        var bytes = Encoding.UTF8.GetBytes(echoed);
        Write($"HTTP/1.1 200 OK\r\nContent-Length: {bytes.Length}\r\n\r\n");
        stream.Write(bytes);
        break;
    }
  }

  private string Program(string body) => $$"""
    use std.http
    use std.http.{Method, Call}
    "http://127.0.0.1:{{Port}}" -> base
    fn show(answer: Result[http.Response, http.HttpError]): string {
      answer >> match {
        Ok(r) { "{r.status} {r.body >> std.binary.to_text ?? "?"}" }
        Err(e) { "error: {e.message}" }
      }
    }
    {{body}}
    """;

  // The program's output on the VM, or natively through the CLI (falling
  // back to the VM where clang isn't).
  private string Run(string body, bool vm)
  {
    var source = Program(body);
    if (vm)
    {
      var output = new StringWriter { NewLine = "\n" };
      Assert.Empty(Pipeline.Run(source, output));
      return output.ToString();
    }

    var path = Path.Combine(_folder, "client.fors");
    File.WriteAllText(path, source);
    var start = new ProcessStartInfo("dotnet")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardOutputEncoding = Encoding.UTF8,
      Environment = { ["FORS_CHECK_LEAKS"] = "1" },
    };
    foreach (var argument in (string[])[typeof(Fors.Cli.Commands.ForsCommand).Assembly.Location, "run", path])
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    var errors = process.StandardError.ReadToEndAsync();
    var result = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    Assert.True(process.ExitCode == 0, errors.Result);
    return result.Replace("\r\n", "\n");
  }

  // A connection is used again by the next GET (or HEAD, PUT, DELETE,
  // OPTIONS) to the same host and port, while a POST takes a new one, which
  // is then left open in turn (the most recent is used first); one the
  // server says to close isn't kept, and the older one is used again.
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void Connections_AreUsedAgain(bool vm)
  {
    var keeping = new TcpListener(IPAddress.Loopback, 0);
    keeping.Start();
    var connections = 0;
    var serving = new Thread(() =>
    {
      while (true)
      {
        TcpClient client;
        try
        {
          client = keeping.AcceptTcpClient();
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException
                                            or InvalidOperationException)
        {
          return;
        }

        var number = Interlocked.Increment(ref connections);
        new Thread(() => KeepAnswering(client, number)) { IsBackground = true }.Start();
      }
    }) { IsBackground = true };
    serving.Start();
    try
    {
      var port = ((IPEndPoint)keeping.LocalEndpoint).Port;
      var body = $$"""
        "http://127.0.0.1:{{port}}" -> keep
        "{keep}/a" >> http.get >> show >> print
        "{keep}/b" >> http.get >> show >> print
        "x" >> bytes >> http.post("{keep}/c", "text/plain") >> show >> print
        "{keep}/d" >> http.get >> show >> print
        "{keep}/close" >> http.get >> show >> print
        "{keep}/e" >> http.get >> show >> print
        """;

      Assert.Equal(
        "200 connection 1, request 1\n200 connection 1, request 2\n200 connection 2, request 1\n" +
        "200 connection 2, request 2\n200 connection 2, request 3\n200 connection 1, request 3\n",
        Run(body, vm));
    }
    finally
    {
      keeping.Stop();
    }
  }

  // Answers each request on the connection with which connection and
  // request it is, keeping the connection open, until a request for /close.
  private static void KeepAnswering(TcpClient client, int number)
  {
    using (client)
    {
      var stream = client.GetStream();
      try
      {
        for (var request = 1; ; request++)
        {
          var head = new List<byte>();
          while (head.Count < 4 || !head[^4..].SequenceEqual("\r\n\r\n"u8.ToArray()))
          {
            var b = stream.ReadByte();
            if (b < 0)
            {
              return;
            }

            head.Add((byte)b);
          }

          var lines = Encoding.UTF8.GetString([.. head]).Split("\r\n");
          var length = lines.Where(l => l.StartsWith("content-length:", StringComparison.OrdinalIgnoreCase))
            .Select(l => int.Parse(l[(l.IndexOf(':') + 1)..])).FirstOrDefault();
          stream.ReadExactly(new byte[length]);
          var close = lines[0].Split(' ')[1] == "/close";
          var bytes = Encoding.UTF8.GetBytes($"connection {number}, request {request}");
          stream.Write(Encoding.UTF8.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Length: {bytes.Length}\r\n{(close ? "Connection: close\r\n" : "")}\r\n"));
          stream.Write(bytes);
          if (close)
          {
            return;
          }
        }
      }
      catch (IOException)
      {
        // the client went away
      }
    }
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void Bodies_AreReadEveryWay(bool vm)
  {
    const string body = """
      "{base}/plain" >> http.get >> show >> print
      "{base}/chunked" >> http.get >> show >> print
      "{base}/until-close" >> http.get >> show >> print
      "{base}/missing" >> http.get >> show >> print
      """;

    Assert.Equal("200 héllo\n200 abcd0123456789\n200 all of it\n404 nope\n", Run(body, vm));
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void Requests_CarryTheirMethodHeadersAndBody(bool vm)
  {
    var body = $$"""
      "{base}/echo?q=1" >> http.get >> show >> print
      "héllo" >> bytes >> http.post("{base}/echo", "text/plain") >> show >> print
      Call(method: Put, url: "{base}/echo", headers: ["X-Thing": "yes"], body: "b" >> bytes) >> http.send >> show >> print
      Call(method: Delete, url: "{base}") >> http.send >> show >> print
      """;

    Assert.Equal(
      $"200 GET /echo?q=1 host=127.0.0.1:{Port} agent=fors type= x= body=\n" +
      $"200 POST /echo host=127.0.0.1:{Port} agent=fors type=text/plain x= body=héllo\n" +
      $"200 PUT /echo host=127.0.0.1:{Port} agent=fors type= x=yes body=b\n" +
      $"200 DELETE / host=127.0.0.1:{Port} agent=fors type= x= body=\n",
      Run(body, vm));
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void Redirects_AreFollowed(bool vm)
  {
    const string body = """
      "{base}/see-other" >> http.get >> show >> print
      "data" >> bytes >> http.post("{base}/see-other", "text/plain") >> show >> print
      "data" >> bytes >> http.post("{base}/keep", "text/plain") >> show >> print
      "{base}/loop" >> http.get >> show >> print
      """;

    var output = Run(body, vm).Split('\n');
    Assert.Equal("200 héllo", output[0]);
    Assert.Equal("200 héllo", output[1]);
    Assert.StartsWith("200 POST /echo", output[2]);
    Assert.EndsWith("body=data", output[2]);
    Assert.Equal("302 ", output[3]);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void NoResponse_IsAnHttpError(bool vm)
  {
    var body = $$"""
      "http://127.0.0.1:1/" >> http.get >> show >> print
      "http://no-such-host.invalid/" >> http.get >> show >> print
      "ftp://example.com" >> http.get >> show >> print
      "{base}/garbage" >> http.get >> show >> print
      "https://127.0.0.1:{{Port}}/" >> http.get >> show >> print
      """;

    var output = Run(body, vm).Split('\n');
    Assert.Equal("error: 127.0.0.1:1 refused the connection", output[0]);
    Assert.Equal("error: can't find the host no-such-host.invalid", output[1]);
    Assert.Equal("error: \"ftp://example.com\" isn't an http or https URL", output[2]);
    Assert.Equal("error: 127.0.0.1 answered with something that isn't HTTP", output[3]);
    Assert.StartsWith("error: a secure connection to 127.0.0.1 failed: ", output[4]);
  }
}
