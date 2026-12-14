using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

namespace Fors.Tests;

// std.http: requests and responses are plain data, so a handler is tested
// by calling it; a server is started through the CLI (on the VM and
// natively) and asked over a socket.
public class HttpTests : IDisposable
{
  private readonly string _folder = Directory.CreateTempSubdirectory("fors-http-").FullName;

  public void Dispose()
  {
    Directory.Delete(_folder, recursive: true);
    GC.SuppressFinalize(this);
  }

  private const string Uses = "use std.http\nuse std.http.{Method, Request, Response}\n";

  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(Uses + source, output);
    Assert.Empty(errors);
    return output.ToString();
  }

  private static string[] Errors(string source) =>
    [.. Pipeline.Compile(Uses + source).Diagnostics.Select(d => d.MessageWithHint)];

  // Handlers, with no server

  [Fact]
  public void ARequest_IsTakenApart()
  {
    const string source = """
      http.request(Get, "/users/a%20b/?page=2&q=x+y&empty") -> r
      r.path >> print
      r.segments >> print
      r.query >> print
      http.request(Post, "/") >> then p { (p.segments, p.query, p.body) } >> print
      http.request(Get, "/a%zz") >> then bad { (bad.path, bad.segments) } >> print
      """;

    Assert.Equal(
      "/users/a b/\n[\"users\", \"a b\"]\n[\"empty\": \"\", \"page\": \"2\", \"q\": \"x y\"]\n([], [:], bytes([]))\n(\"/a%zz\", [])\n",
      Run(source));
  }

  [Fact]
  public void AHandler_IsCalledLikeAnyFunction()
  {
    const string source = """
      fn route(request: Request): Response {
        (request.method, request.segments) >> match {
          (Get, []) { "home" >> http.text }
          (Get, ["users", id]) { "user {id}" >> http.text }
          (Post, ["echo"]) { request >> http.body_text ?? "" >> http.text >> http.with_status(201) }
          _ { http.not_found() }
        }
      }
      fn shown(r: Response): (int, string) { (r.status, r.body >> std.binary.to_text ?? "") }
      http.request(Get, "/") >> route >> shown >> print
      http.request(Get, "/users/7") >> route >> shown >> then (_, body) { body } >> print
      http.request(Post, "/echo") with(body: "hi" >> bytes) >> route >> shown >> print
      http.request(Delete, "/users/7") >> route >> then r { r.status } >> print
      """;

    Assert.Equal("(200, \"home\")\nuser 7\n(201, \"hi\")\n404\n", Run(source));
  }

  [Fact]
  public void AResponse_IsWrittenAsItIsSent()
  {
    const string source = """
      "héllo" >> http.text >> http.with_header("X-Kind", "test") >> http.written >> std.binary.to_text ?? "" >> print
      """;

    Assert.Equal(
      "HTTP/1.1 200 OK\r\nconnection: close\r\ncontent-length: 6\r\ncontent-type: text/plain; charset=utf-8\r\n" +
      "x-kind: test\r\n\r\nhéllo\n",
      Run(source));
  }

  [Fact]
  public void TheResponseHelpers_GiveTheirStatusAndHeaders()
  {
    const string source = """
      use std.json
      "<p>hi</p>" >> http.html >> then r { r.headers >> get("content-type") } >> print
      [("a", json.Int(1))] >> std.maps.from_entries >> json.Object >> http.json
        >> then r { (r.body >> std.binary.to_text ?? "", r.headers) } >> print
      "/home" >> http.redirect >> then r { (r.status, r.headers, r.body) } >> print
      "no" >> http.bad_request >> then r { (r.status, r.body >> std.binary.to_text ?? "") } >> print
      [137, 80] >> bytes >> http.binary("image/png") >> then r { (r.body, r.headers) } >> print
      http.not_found() >> then r { r.status } >> print
      """;

    Assert.Equal(
      "text/html; charset=utf-8\n(\"\\{\\\"a\\\":1}\", [\"content-type\": \"application/json\"])\n" +
      "(303, [\"location\": \"/home\"], bytes([]))\n(400, \"no\")\n(bytes([137, 80]), [\"content-type\": \"image/png\"])\n404\n",
      Run(source));
  }

  // http.json takes any Jsonable value: the program's own types, lists and
  // maps of them, and Json built by hand.
  [Fact]
  public void AJsonableValue_IsAJsonResponse()
  {
    const string source = """
      use std.json
      struct Point: json.Jsonable { x: int, y: int }
      Point(x: 1, y: 2) >> http.json >> then r { (r.body >> std.binary.to_text ?? "", r.headers) } >> print
      [Point(x: 1, y: 2), Point(x: 3, y: 4)] >> http.json >> then r { r.body >> std.binary.to_text ?? "" } >> print
      ["points": [Point(x: 5, y: 6)]] >> http.json >> then r { r.body >> std.binary.to_text ?? "" } >> print
      """;

    Assert.Equal(
      "(\"\\{\\\"x\\\":1,\\\"y\\\":2}\", [\"content-type\": \"application/json\"])\n"
      + "[{\"x\":1,\"y\":2},{\"x\":3,\"y\":4}]\n"
      + "{\"points\":[{\"x\":5,\"y\":6}]}\n",
      Run(source));
  }

  [Fact]
  public void StagesThatMayStopARequest_ChainWithTheResultPipe()
  {
    const string source = """
      fn authenticate(request: Request): Result[Request, Response] {
        if request.headers >> has("authorization") { Ok(request) } else { Err("who?" >> http.text >> http.with_status(401)) }
      }
      fn route(request: Request): Response { "hello" >> http.text }
      http.request(Get, "/") >> authenticate ?>> route >> http.either >> then r { r.status } >> print
      http.request(Get, "/") with(headers: ["authorization": "yes"]) >> authenticate ?>> route >> http.either
        >> then r { r.status } >> print
      """;

    Assert.Equal("401\n200\n", Run(source));
  }

  [Theory]
  [InlineData("GET", "Get")]
  [InlineData("DELETE", "Delete")]
  [InlineData("BREW", "Other(\"BREW\")")]
  public void AMethod_IsReadFromItsName(string name, string expected)
  {
    Assert.Equal(expected + "\n", Run($"\"{name}\" >> http.method >> print"));
  }

  // Handlers keep no state in mut globals: they run as tasks

  [Fact]
  public void AHandlerChangingAMutGlobal_IsAnError()
  {
    const string source = """
      0 -> mut hits
      fn bump() { hits + 1 => hits }
      fn route(request: Request): Response {
        bump()
        request.path >> http.text
      }
      http.Server(port: 0) >> http.serve(route) -> _a
      http.Server(port: 0) >> http.serve(fn(_r: Request): Response {
        hits + 1 => hits
        http.not_found()
      }) -> _b
      """;

    // the read and the change, in `bump` and in the lambda
    var errors = Errors(source);
    Assert.Equal(4, errors.Count(e => e == "a task can't use the mut global 'hits' " +
      "(pass the value in, or keep the state in a task of its own, as http.serve_state does for a server)"));
  }

  [Fact]
  public void AHandlersOwnMutLocals_AreFine()
  {
    const string source = """
      0 -> mut hits
      fn route(request: Request): Response {
        0 -> mut local
        local + 1 => local
        request.path >> http.text
      }
      hits + 1 => hits
      http.Server(port: 0) >> http.serve(route) -> _a
      """;

    Assert.Empty(Errors(source));
  }

  // A real server

  private const string Server = """
    use std.http
    use std.http.{Method, Request, Response}

    fn route(visits: int, request: Request): (int, Response) {
      (request.method, request.segments) >> match {
        (Get, []) { (visits + 1, "visit {visits + 1}" >> http.text) }
        (Get, ["users", id]) { (visits, "user {id}, page {request.query >> get("page") ?? "1"}" >> http.text) }
        (Post, ["echo"]) { (visits, "you sent: {request >> http.body_text ?? "?"}" >> http.text) }
        (Get, ["boom"]) { (visits + 100, "{1 / 0}" >> http.text) }
        _ { (visits, http.not_found()) }
      }
    }

    http.Server(port: 0) >> http.serve_state(0, route) >> print
    """;

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task AServer_AnswersOverASocket(bool vm)
  {
    var path = Path.Combine(_folder, "server.fors");
    await File.WriteAllTextAsync(path, Server);
    var cli = typeof(Fors.Cli.Commands.ForsCommand).Assembly.Location;
    var start = new ProcessStartInfo("dotnet")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardErrorEncoding = Encoding.UTF8,
    };
    foreach (var argument in (string[])[cli, "run", .. vm ? ["--vm"] : Array.Empty<string>(), path])
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    try
    {
      var port = await ListeningPort(process);
      Assert.Equal("HTTP/1.1 200 OK|visit 1", await Ask(port, "GET / HTTP/1.1\r\nHost: x\r\n\r\n"));
      Assert.Equal("HTTP/1.1 200 OK|user a b, page 3",
        await Ask(port, "GET /users/a%20b?page=3 HTTP/1.1\r\n\r\n"));
      Assert.Equal("HTTP/1.1 200 OK|you sent: héllo",
        await Ask(port, "POST /echo HTTP/1.1\r\nContent-Length: 6\r\n\r\nhéllo"));
      Assert.Equal("HTTP/1.1 404 Not Found|not found", await Ask(port, "GET /nope HTTP/1.1\r\n\r\n"));
      Assert.Equal("HTTP/1.1 500 Internal Server Error|internal server error",
        await Ask(port, "GET /boom HTTP/1.1\r\n\r\n"));
      Assert.Equal("HTTP/1.1 400 Bad Request|a malformed request line", await Ask(port, "GARBAGE\r\n\r\n"));
      // the failed request changed nothing
      Assert.Equal("HTTP/1.1 200 OK|visit 2", await Ask(port, "GET / HTTP/1.1\r\n\r\n"));
    }
    finally
    {
      process.Kill(entireProcessTree: true);
    }
  }

  // Each connection is served by a task of its own: a slow handler, or a
  // client that connects and sends nothing, holds up no other request.
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task Requests_AreServedSideBySide(bool vm)
  {
    var path = Path.Combine(_folder, "side.fors");
    await File.WriteAllTextAsync(path, """
      use std.http
      use std.http.{Method, Request, Response}
      use std.time.durations
      fn route(request: Request): Response {
        request.segments >> match {
          ["slow"] {
            durations.seconds(3) >> durations.sleep
            "slow" >> http.text
          }
          _ { "fast" >> http.text }
        }
      }
      http.Server(port: 0) >> http.serve(route) >> print
      """);
    var cli = typeof(Fors.Cli.Commands.ForsCommand).Assembly.Location;
    var start = new ProcessStartInfo("dotnet")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardErrorEncoding = Encoding.UTF8,
    };
    foreach (var argument in (string[])[cli, "run", .. vm ? ["--vm"] : Array.Empty<string>(), path])
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    try
    {
      var port = await ListeningPort(process);
      using var silent = new TcpClient();
      await silent.ConnectAsync("127.0.0.1", port);
      var slow = Ask(port, "GET /slow HTTP/1.1\r\n\r\n");
      await Task.Delay(200);
      Assert.Equal("HTTP/1.1 200 OK|fast", await Ask(port, "GET /fast HTTP/1.1\r\n\r\n"));
      Assert.False(slow.IsCompleted);
      Assert.Equal("HTTP/1.1 200 OK|slow", await slow);
    }
    finally
    {
      process.Kill(entireProcessTree: true);
    }
  }

  // A port taken already: serve gives the Err and writes it to stderr, in
  // words of its own rather than the system's (localized) text, the same
  // on both backends.
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task AServerThatCantStart_SaysWhy(bool vm)
  {
    using var taken = new TcpListener(System.Net.IPAddress.Loopback, 0);
    taken.Start();
    var port = ((System.Net.IPEndPoint)taken.LocalEndpoint).Port;
    var path = Path.Combine(_folder, "taken.fors");
    File.WriteAllText(path, Uses + $"http.Server(port: {port}) >> http.serve(fn(_r: Request): Response {{ http.not_found() }}) >> print\n");
    var cli = typeof(Fors.Cli.Commands.ForsCommand).Assembly.Location;
    var start = new ProcessStartInfo("dotnet")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardErrorEncoding = Encoding.UTF8,
      StandardOutputEncoding = Encoding.UTF8,
    };
    foreach (var argument in (string[])[cli, "run", .. vm ? ["--vm"] : Array.Empty<string>(), path])
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    var output = process.StandardOutput.ReadToEndAsync();
    var errors = await process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();

    Assert.Equal($"Err(HttpError(message: \"port {port} is already in use\"))\n", (await output).Replace("\r\n", "\n"));
    Assert.Contains($"ERROR http: can't serve reason=\"port {port} is already in use\"", errors);
  }

  // The port from the line the server writes once it listens.
  private static async Task<int> ListeningPort(Process process)
  {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
    while (await process.StandardError.ReadLineAsync(timeout.Token) is { } line)
    {
      const string listening = "INFO  http: listening url=http://127.0.0.1:";
      if (line.IndexOf(listening, StringComparison.Ordinal) is var at and >= 0)
      {
        return int.Parse(line[(at + listening.Length)..]);
      }
    }

    throw new InvalidOperationException("the server never listened");
  }

  // The response's status line and body, joined by `|`.
  private static async Task<string> Ask(int port, string request)
  {
    using var client = new TcpClient();
    await client.ConnectAsync("127.0.0.1", port);
    var stream = client.GetStream();
    await stream.WriteAsync(Encoding.UTF8.GetBytes(request));
    var (status, _, body) = await ReadResponse(stream);
    return $"{status}|{body}";
  }

  // One response read off a connection that may stay open: its status
  // line, headers (names lower-cased) and body, read by its length.
  private static async Task<(string Status, Dictionary<string, string> Headers, string Body)> ReadResponse(Stream stream,
    bool headOnly = false)
  {
    var head = new List<byte>();
    var one = new byte[1];
    while (!(head.Count >= 4 && head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n'))
    {
      if (await stream.ReadAsync(one) == 0)
      {
        throw new EndOfStreamException("the connection ended in a response's head");
      }

      head.Add(one[0]);
    }

    var lines = Encoding.UTF8.GetString([.. head]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
    var headers = lines.Skip(1).Select(l => l.Split(':', 2))
      .ToDictionary(p => p[0].Trim().ToLowerInvariant(), p => p[1].Trim());
    var body = new byte[headOnly ? 0 : int.Parse(headers["content-length"])];
    await stream.ReadExactlyAsync(body);
    return (lines[0], headers, Encoding.UTF8.GetString(body));
  }

  // A HEAD request is answered as the GET it asks about, without the body
  // (its length still said), and a chunked request body is read whole.
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task HeadAndChunkedBodies_AreHandled(bool vm)
  {
    var path = Path.Combine(_folder, "head.fors");
    await File.WriteAllTextAsync(path, """
      use std.http
      use std.http.{Method, Request, Response}
      fn route(request: Request): Response {
        (request.method, request.segments) >> match {
          (Get, ["hello"]) { "hello there" >> http.text }
          (Post, ["echo"]) { "got {request >> http.body_text ?? "?"}" >> http.text }
          _ { http.not_found() }
        }
      }
      http.Server(port: 0) >> http.serve(route) >> print
      """);
    var cli = typeof(Fors.Cli.Commands.ForsCommand).Assembly.Location;
    var start = new ProcessStartInfo("dotnet")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardErrorEncoding = Encoding.UTF8,
    };
    foreach (var argument in (string[])[cli, "run", .. vm ? ["--vm"] : Array.Empty<string>(), path])
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    try
    {
      var port = await ListeningPort(process);
      using var client = new TcpClient();
      await client.ConnectAsync("127.0.0.1", port);
      var stream = client.GetStream();

      await stream.WriteAsync(Encoding.UTF8.GetBytes("HEAD /hello HTTP/1.1\r\nHost: x\r\n\r\n"));
      var (status, headers, _) = await ReadResponse(stream, headOnly: true);
      Assert.Equal(("HTTP/1.1 200 OK", "11"), (status, headers["content-length"]));

      // no body followed it: the next response on the connection is whole
      await stream.WriteAsync(Encoding.UTF8.GetBytes(
        "POST /echo HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\n\r\n" +
        "6\r\nhello \r\n9;note=x\r\nin chunks\r\n0\r\nX-Trailer: 1\r\n\r\n"));
      var (_, _, body) = await ReadResponse(stream);
      Assert.Equal("got hello in chunks", body);
    }
    finally
    {
      process.Kill(entireProcessTree: true);
    }
  }

  // On SIGTERM a server stops gracefully: a connection waiting for its next
  // request is closed at once, a request being answered finishes (with
  // `connection: close`), new connections are refused, and serve returns,
  // so the program goes on after it and ends with 0. Through `fors run`,
  // which passes the signal on to a native program it runs.
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task OnSigterm_AServer_FinishesItsRequestsAndStops(bool vm)
  {
    if (OperatingSystem.IsWindows())
    {
      return;
    }

    var path = Path.Combine(_folder, "stop.fors");
    await File.WriteAllTextAsync(path, """
      use std.http
      use std.http.{Request, Response}
      use std.time.durations
      fn route(request: Request): Response {
        if request.path == "/slow" { durations.milliseconds(1500) >> durations.sleep }
        "at {request.path}" >> http.text
      }
      http.Server(port: 0) >> http.serve(route) >> print
      "after serve" >> print
      """);
    var cli = typeof(Fors.Cli.Commands.ForsCommand).Assembly.Location;
    var start = new ProcessStartInfo("dotnet")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardErrorEncoding = Encoding.UTF8,
    };
    foreach (var argument in (string[])[cli, "run", .. vm ? ["--vm"] : Array.Empty<string>(), path])
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    try
    {
      var port = await ListeningPort(process);
      var output = process.StandardOutput.ReadToEndAsync();

      using var idle = new TcpClient();
      await idle.ConnectAsync("127.0.0.1", port);
      var idleStream = idle.GetStream();
      await idleStream.WriteAsync("GET /a HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray());
      var (_, idleHeaders, _) = await ReadResponse(idleStream);
      Assert.Equal("keep-alive", idleHeaders["connection"]);

      using var slow = new TcpClient();
      await slow.ConnectAsync("127.0.0.1", port);
      var slowStream = slow.GetStream();
      await slowStream.WriteAsync("GET /slow HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray());
      await Task.Delay(300);

      using (var kill = Process.Start("kill", ["-TERM", process.Id.ToString()]))
      {
        await kill.WaitForExitAsync();
      }

      using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
      // the idle connection is closed at once
      Assert.Equal(0, await idleStream.ReadAsync(new byte[1], timeout.Token));
      // the request in flight finishes, and its connection is then closed
      var (status, headers, body) = await ReadResponse(slowStream);
      Assert.Equal(("HTTP/1.1 200 OK", "at /slow", "close"), (status, body, headers["connection"]));
      Assert.Equal(0, await slowStream.ReadAsync(new byte[1], timeout.Token));
      // nothing new is taken
      await Assert.ThrowsAnyAsync<SocketException>(async () =>
      {
        using var late = new TcpClient();
        await late.ConnectAsync("127.0.0.1", port, timeout.Token);
      });

      await process.WaitForExitAsync(timeout.Token);
      Assert.Equal(0, process.ExitCode);
      Assert.Equal("Ok(none)\nafter serve\n", (await output).ReplaceLineEndings("\n"));
    }
    finally
    {
      process.Kill(entireProcessTree: true);
    }
  }

  // An HTTP/1.1 connection stays open for the next request, until the
  // client asks to close it; an HTTP/1.0 one is closed after its response.
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task AConnection_IsKeptOpenBetweenRequests(bool vm)
  {
    var path = Path.Combine(_folder, "keep.fors");
    await File.WriteAllTextAsync(path, """
      use std.http
      use std.http.{Request, Response}
      fn route(request: Request): Response { "at {request.path}" >> http.text }
      http.Server(port: 0) >> http.serve(route) >> print
      """);
    var cli = typeof(Fors.Cli.Commands.ForsCommand).Assembly.Location;
    var start = new ProcessStartInfo("dotnet")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardErrorEncoding = Encoding.UTF8,
    };
    foreach (var argument in (string[])[cli, "run", .. vm ? ["--vm"] : Array.Empty<string>(), path])
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    try
    {
      var port = await ListeningPort(process);
      using (var client = new TcpClient())
      {
        await client.ConnectAsync("127.0.0.1", port);
        var stream = client.GetStream();
        foreach (var (target, last) in new (string, bool)[] { ("/a", false), ("/b", false), ("/c", true) })
        {
          var close = last ? "Connection: close\r\n" : "";
          await stream.WriteAsync(Encoding.UTF8.GetBytes($"GET {target} HTTP/1.1\r\nHost: x\r\n{close}\r\n"));
          var (status, headers, body) = await ReadResponse(stream);
          Assert.Equal(("HTTP/1.1 200 OK", $"at {target}"), (status, body));
          Assert.Equal(last ? "close" : "keep-alive", headers["connection"]);
        }

        // then the server closes it
        Assert.Equal(0, await stream.ReadAsync(new byte[1]));
      }

      using (var old = new TcpClient())
      {
        await old.ConnectAsync("127.0.0.1", port);
        var stream = old.GetStream();
        await stream.WriteAsync(Encoding.UTF8.GetBytes("GET /old HTTP/1.0\r\n\r\n"));
        var (_, headers, body) = await ReadResponse(stream);
        Assert.Equal(("close", "at /old"), (headers["connection"], body));
        Assert.Equal(0, await stream.ReadAsync(new byte[1]));
      }
    }
    finally
    {
      process.Kill(entireProcessTree: true);
    }
  }
}
