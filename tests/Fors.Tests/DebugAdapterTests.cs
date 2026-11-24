using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json.Nodes;
using Fors.LanguageServer.Debugging;
using Fors.LanguageServer.Protocol;

namespace Fors.Tests;

// The Debug Adapter Protocol, as VS Code speaks it: an adapter on a thread
// of its own, talked to over pipes, since the program runs on yet another
// thread and the test answers its events.
public sealed class DebugAdapterTests : IDisposable
{
  private readonly string _folder = Directory.CreateTempSubdirectory("fors-dap-").FullName;

  private readonly AnonymousPipeServerStream _toAdapter = new(PipeDirection.Out);

  private readonly AnonymousPipeServerStream _fromAdapter = new(PipeDirection.In);

  private readonly MessageTransport _client;

  private readonly BlockingCollection<JsonObject> _received = [];

  private readonly Thread _adapter;

  private int _seq;

  public DebugAdapterTests()
  {
    var adapterInput = new AnonymousPipeClientStream(PipeDirection.In, _toAdapter.ClientSafePipeHandle);
    var adapterOutput = new AnonymousPipeClientStream(PipeDirection.Out, _fromAdapter.ClientSafePipeHandle);
    _adapter = new Thread(() =>
    {
      try
      {
        new DebugAdapter(new MessageTransport(adapterInput, adapterOutput), TextWriter.Null).Run();
      }
      catch (Exception ex) when (ex is IOException or ObjectDisposedException)
      {
        // the test ended and closed the pipes
      }
      finally
      {
        // the adapter's ends closed, as its process ending closes them, so
        // the reader below sees the end and disposing the pipes never waits
        // on a read
        adapterInput.Dispose();
        adapterOutput.Dispose();
      }
    }, 16 * 1024 * 1024) { IsBackground = true };
    _adapter.Start();
    _client = new MessageTransport(_fromAdapter, _toAdapter);
    new Thread(() =>
    {
      try
      {
        while (_client.Read() is { } message)
        {
          _received.Add((JsonObject)JsonNode.Parse(message)!);
        }
      }
      catch (Exception ex) when (ex is IOException or ObjectDisposedException)
      {
        // the test ended and closed the pipes
      }
    }) { IsBackground = true }.Start();
  }

  public void Dispose()
  {
    _toAdapter.Dispose();
    _fromAdapter.Dispose();
    Directory.Delete(_folder, recursive: true);
  }

  private string Program(string source)
  {
    var path = Path.Combine(_folder, "main.fors");
    File.WriteAllText(path, source);
    return path;
  }

  private void Request(string command, JsonObject? arguments = null)
  {
    var message = new JsonObject { ["seq"] = ++_seq, ["type"] = "request", ["command"] = command };
    if (arguments is not null)
    {
      message["arguments"] = arguments;
    }

    _client.Write(message.ToJsonString());
  }

  // The next message that is this response or event, the others before it
  // kept in `skipped`.
  private JsonObject Expect(string kind, string name, List<JsonObject>? skipped = null)
  {
    while (_received.TryTake(out var message, TimeSpan.FromSeconds(20)))
    {
      if ((string?)message["type"] == kind && (string?)message[kind == "event" ? "event" : "command"] == name)
      {
        return message;
      }

      skipped?.Add(message);
    }

    Assert.Fail($"no {kind} '{name}' came");
    return null!;
  }

  private JsonObject Ask(string command, JsonObject? arguments = null)
  {
    Request(command, arguments);
    var response = Expect("response", command);
    Assert.True((bool?)response["success"], (string?)response["message"]);
    return response["body"] as JsonObject ?? [];
  }

  private void Start(string program, int[] breakpoints, bool noDebug = false)
  {
    Ask("initialize", new JsonObject { ["adapterID"] = "fors" });
    Expect("event", "initialized");
    Ask("launch", new JsonObject { ["program"] = program, ["noDebug"] = noDebug });
    var lines = new JsonArray();
    foreach (var line in breakpoints)
    {
      lines.Add((JsonNode)new JsonObject { ["line"] = line });
    }

    Ask("setBreakpoints", new JsonObject
    {
      ["source"] = new JsonObject { ["path"] = program },
      ["breakpoints"] = lines,
    });
    Ask("configurationDone");
  }

  [Fact]
  public void ABreakpoint_StopsTheProgram_WhoseFramesAndVariablesCanBeRead()
  {
    var program = Program("fn double(n: int): int {\n  n * 2\n}\n[1, 2] -> xs\ndouble(3) >> print\nxs >> print\n");
    Start(program, [2]);

    Assert.Equal("breakpoint", (string?)Expect("event", "stopped")["body"]!["reason"]);
    var frames = (JsonArray)Ask("stackTrace", new JsonObject { ["threadId"] = 1 })["stackFrames"]!;
    Assert.Equal(["double:2", "main:5"], frames.Select(f => $"{(string?)f!["name"]}:{(int?)f["line"]}"));
    Assert.Equal(program, (string?)frames[0]!["source"]!["path"]);

    var scopes = (JsonArray)Ask("scopes", new JsonObject { ["frameId"] = 1 })["scopes"]!;
    Assert.Equal(["Locals", "Globals"], scopes.Select(s => (string?)s!["name"]));
    var locals = (JsonArray)Ask("variables", new JsonObject
    {
      ["variablesReference"] = (int?)scopes[0]!["variablesReference"],
    })["variables"]!;
    Assert.Equal(["n=3"], locals.Select(v => $"{(string?)v!["name"]}={(string?)v["value"]}"));

    var globals = (JsonArray)Ask("variables", new JsonObject
    {
      ["variablesReference"] = (int?)scopes[1]!["variablesReference"],
    })["variables"]!;
    var xs = globals.Single(v => (string?)v!["name"] == "xs")!;
    Assert.Equal("[1, 2]", (string?)xs["value"]);
    var items = (JsonArray)Ask("variables", new JsonObject
    {
      ["variablesReference"] = (int?)xs["variablesReference"],
    })["variables"]!;
    Assert.Equal(["[0]=1", "[1]=2"], items.Select(v => $"{(string?)v!["name"]}={(string?)v["value"]}"));

    Ask("continue", new JsonObject { ["threadId"] = 1 });
    var skipped = new List<JsonObject>();
    Assert.Equal(0, (int?)Expect("event", "exited", skipped)["body"]!["exitCode"]);
    Assert.Equal("6\n[1, 2]\n", string.Concat(skipped.Where(m => (string?)m["event"] == "output")
      .Select(m => (string?)m["body"]!["output"])));
    Expect("event", "terminated");
    Ask("disconnect");
  }

  // A program's tasks are threads: a breakpoint in a task's code stops in
  // that thread, and every thread's frames can be read.
  [Fact]
  public void Tasks_AreThreads()
  {
    var program = Program("use std.tasks\nfn square(n: int): int {\n  n * n\n}\n[3] >> tasks.map(square) >> print\n");
    Start(program, [3]);

    var stopped = Expect("event", "stopped")["body"]!;
    var thread = (int?)stopped["threadId"] ?? 0;
    Assert.NotEqual(1, thread);
    var threads = (JsonArray)Ask("threads")["threads"]!;
    Assert.Equal(["1 main", $"{thread} task {thread - 1}"],
      threads.Select(t => $"{(int?)t!["id"]} {(string?)t["name"]}"));

    var inTask = (JsonArray)Ask("stackTrace", new JsonObject { ["threadId"] = thread })["stackFrames"]!;
    Assert.Equal(["1 square:3"], inTask.Select(f => $"{(int?)f!["id"]} {(string?)f["name"]}:{(int?)f["line"]}"));
    var inMain = (JsonArray)Ask("stackTrace", new JsonObject { ["threadId"] = 1 })["stackFrames"]!;
    Assert.Equal(["100001 main:5"], inMain.Select(f => $"{(int?)f!["id"]} {(string?)f["name"]}:{(int?)f["line"]}"));
    var squared = Ask("evaluate", new JsonObject { ["expression"] = "n * 10", ["frameId"] = 1 });
    Assert.Equal("30", (string?)squared["result"]);

    Ask("continue", new JsonObject { ["threadId"] = thread });
    var skipped = new List<JsonObject>();
    Assert.Equal(0, (int?)Expect("event", "exited", skipped)["body"]!["exitCode"]);
    Assert.Equal("[9]\n", string.Concat(skipped.Where(m => (string?)m["event"] == "output")
      .Select(m => (string?)m["body"]!["output"])));
    Ask("disconnect");
  }

  [Fact]
  public void AnExpression_IsEvaluatedInTheFrameAskedFor()
  {
    var program = Program("fn double(n: int): int {\n  n * 2\n}\n[1, 2] -> xs\ndouble(3) >> print\n");
    Start(program, [2]);
    Expect("event", "stopped");

    var inner = Ask("evaluate", new JsonObject { ["expression"] = "n * 10", ["frameId"] = 1, ["context"] = "watch" });
    Assert.Equal("30", (string?)inner["result"]);
    var outer = Ask("evaluate", new JsonObject { ["expression"] = "xs", ["frameId"] = 2, ["context"] = "hover" });
    Assert.Equal("[1, 2]", (string?)outer["result"]);
    var items = (JsonArray)Ask("variables", new JsonObject
    {
      ["variablesReference"] = (int?)outer["variablesReference"],
    })["variables"]!;
    Assert.Equal(["[0]=1", "[1]=2"], items.Select(v => $"{(string?)v!["name"]}={(string?)v["value"]}"));

    Request("evaluate", new JsonObject { ["expression"] = "n + \"a\"", ["frameId"] = 1 });
    var failed = Expect("response", "evaluate");
    Assert.False((bool?)failed["success"]);
    Assert.Equal("expected int, found string", (string?)failed["message"]);
    Ask("disconnect");
  }

  [Fact]
  public void ALogpointAndAConditionalBreakpoint_ComeOverTheProtocol()
  {
    var program = Program("0..4 >> for i {\n  i * 2 -> twice\n  twice >> print\n}\n");
    var capabilities = Ask("initialize");
    Assert.True((bool?)capabilities["supportsLogPoints"]);
    Assert.True((bool?)capabilities["supportsConditionalBreakpoints"]);
    Assert.True((bool?)capabilities["supportsHitConditionalBreakpoints"]);
    Expect("event", "initialized");
    Ask("launch", new JsonObject { ["program"] = program });
    Ask("setBreakpoints", new JsonObject
    {
      ["source"] = new JsonObject { ["path"] = program },
      ["breakpoints"] = new JsonArray(
        new JsonObject { ["line"] = 2, ["logMessage"] = "i={i}" },
        new JsonObject { ["line"] = 3, ["condition"] = "twice == 4" }),
    });
    Ask("configurationDone");

    var skipped = new List<JsonObject>();
    Expect("event", "stopped", skipped);
    var frames = (JsonArray)Ask("stackTrace", new JsonObject { ["threadId"] = 1 })["stackFrames"]!;
    Assert.Equal(3, (int?)frames[0]!["line"]);
    Ask("continue", new JsonObject { ["threadId"] = 1 });
    Expect("event", "terminated", skipped);
    var console = skipped.Where(m => (string?)m["event"] == "output" && (string?)m["body"]!["category"] == "console")
      .Select(m => (string?)m["body"]!["output"]);
    Assert.Equal(["i=0\n", "i=1\n", "i=2\n", "i=3\n"], console);
    Ask("disconnect");
  }

  [Fact]
  public void SteppingOver_StopsAtTheNextLine()
  {
    var program = Program("1 -> a\na + 1 -> b\nb >> print\n");
    Start(program, [1]);
    Expect("event", "stopped");

    Ask("next", new JsonObject { ["threadId"] = 1 });
    Assert.Equal("step", (string?)Expect("event", "stopped")["body"]!["reason"]);
    var frames = (JsonArray)Ask("stackTrace", new JsonObject { ["threadId"] = 1 })["stackFrames"]!;
    Assert.Equal(2, (int?)frames[0]!["line"]);
    Ask("disconnect");
  }

  [Fact]
  public void ARunWithoutDebugging_NeverStops()
  {
    var program = Program("1 -> a\na >> print\n");
    Start(program, [1], noDebug: true);

    var skipped = new List<JsonObject>();
    Expect("event", "terminated", skipped);
    Assert.DoesNotContain(skipped, m => (string?)m["event"] == "stopped");
    Ask("disconnect");
  }

  [Fact]
  public void AProgramWithErrors_ShowsThemAndEnds()
  {
    var program = Program("undefined_name >> print\n");
    Ask("initialize");
    Expect("event", "initialized");

    Request("launch", new JsonObject { ["program"] = program });
    var skipped = new List<JsonObject>();
    Expect("event", "terminated", skipped);
    var output = string.Concat(skipped.Where(m => (string?)m["event"] == "output")
      .Select(m => (string?)m["body"]!["output"]));
    Assert.Contains("main.fors:1:1: error: 'undefined_name' is not defined", output);
    Assert.Contains(skipped, m => (string?)m["event"] == "exited" && (int?)m["body"]!["exitCode"] == 1);
    Ask("disconnect");
  }

  // An editor that has gone away while the program still runs: writing to
  // it fails, which mustn't end the adapter's process from the program's
  // thread or from its own.
  [Fact]
  public void AClientThatHasGone_DoesntCrashTheAdapter()
  {
    var program = Program("0 -> mut i\nwhile i < 1000 { i + 1 => i }\ni >> print\n");
    var requests = new MemoryStream();
    var transport = new MessageTransport(requests, requests);
    var seq = 0;
    foreach (var (command, arguments) in (List<(string, JsonObject)>)
             [("initialize", []), ("launch", new JsonObject { ["program"] = program, ["noDebug"] = true }),
              ("configurationDone", [])])
    {
      transport.Write(new JsonObject
      {
        ["seq"] = ++seq, ["type"] = "request", ["command"] = command, ["arguments"] = arguments,
      }.ToJsonString());
    }

    requests.Position = 0;
    var adapter = new DebugAdapter(new MessageTransport(requests, new GoneStream()), TextWriter.Null);

    Assert.Equal(0, adapter.Run());
    // the program's thread ends after the requests run out; give it time to
    // send its events into the closed stream
    Thread.Sleep(500);
  }

  private sealed class GoneStream : Stream
  {
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => throw new IOException("Pipe is broken.");
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new IOException("Pipe is broken.");
  }
}
