using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fors.Debugging;
using Fors.LanguageServer.Protocol;

namespace Fors.LanguageServer.Debugging;

// The Debug Adapter Protocol, for VS Code's debugger: `fors-language-server
// --debug-adapter`, over stdin and stdout with the same framing as the
// language server. A launch compiles the program for the debugger (see
// DebugSession), which starts once the editor has sent its breakpoints
// (configurationDone); the program runs on its own thread, whose output,
// pauses and end come here as events. One thread, id 1. Requests are
// handled one at a time on the thread reading them; events from the
// program's thread go through the same lock when written.
internal sealed class DebugAdapter(MessageTransport transport, TextWriter logger)
{
  private readonly Lock _writing = new();

  private int _seq;

  private DebugSession? _session;

  private bool _configured;

  private bool _noDebug;

  private bool _stopOnEntry;

  private bool _started;

  private string[] _arguments = [];

  // Breakpoints the editor sent before the program was compiled, by file.
  private readonly Dictionary<string, List<DebugBreakpoint>> _pendingBreakpoints = [];

  // The variables a stop's references stand for (a frame's locals, the
  // globals, a value's parts); given out while paused, forgotten on going on.
  // An evaluation's answer gives them out from the program's thread, so
  // they are only touched under _referencesLock.
  private readonly Dictionary<int, Func<IReadOnlyList<DebugVariable>>> _references = [];

  private readonly Lock _referencesLock = new();

  private bool _disconnected;

  public int Run()
  {
    while (!_disconnected && transport.Read() is { } message)
    {
      JsonObject request;
      try
      {
        request = JsonNode.Parse(message) as JsonObject ?? throw new JsonException("not an object");
      }
      catch (JsonException ex)
      {
        logger.WriteLine($"[debug] can't read a message: {ex.Message}");
        continue;
      }

      if ((string?)request["type"] != "request")
      {
        continue;
      }

      var command = (string?)request["command"] ?? "";
      var arguments = request["arguments"] as JsonObject ?? [];
      try
      {
        Handle(request, command, arguments);
      }
      catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException
                                   or UnauthorizedAccessException or ArgumentException or FormatException)
      {
        Respond(request, success: false, message: ex.Message);
      }
    }

    _session?.Stop();
    return 0;
  }

  private void Handle(JsonObject request, string command, JsonObject arguments)
  {
    switch (command)
    {
      case "initialize":
        Respond(request, body: new JsonObject
        {
          ["supportsConfigurationDoneRequest"] = true,
          ["supportsTerminateRequest"] = true,
          ["supportsEvaluateForHovers"] = true,
          ["supportsConditionalBreakpoints"] = true,
          ["supportsHitConditionalBreakpoints"] = true,
          ["supportsLogPoints"] = true,
        });
        SendEvent("initialized");
        break;
      case "launch":
        Launch(request, arguments);
        break;
      case "setBreakpoints":
        SetBreakpoints(request, arguments);
        break;
      case "setExceptionBreakpoints":
        Respond(request, body: new JsonObject { ["breakpoints"] = new JsonArray() });
        break;
      case "configurationDone":
        _configured = true;
        Respond(request);
        StartIfReady();
        break;
      case "threads":
        Threads(request);
        break;
      case "stackTrace":
        StackTrace(request, arguments);
        break;
      case "scopes":
        Scopes(request, arguments);
        break;
      case "variables":
        Variables(request, arguments);
        break;
      case "evaluate":
        Evaluate(request, arguments);
        break;
      case "continue":
        Go(request, s => s.Continue(), new JsonObject { ["allThreadsContinued"] = true });
        break;
      case "next":
        Go(request, s => s.StepOver());
        break;
      case "stepIn":
        Go(request, s => s.StepIn());
        break;
      case "stepOut":
        Go(request, s => s.StepOut());
        break;
      case "pause":
        _session?.Pause();
        Respond(request);
        break;
      case "terminate":
        _session?.Stop();
        Respond(request);
        break;
      case "disconnect":
        _session?.Stop();
        Respond(request);
        _disconnected = true;
        break;
      default:
        Respond(request, success: false, message: $"'{command}' isn't supported");
        break;
    }
  }

  // Compiles the program; it starts once the editor has sent its
  // breakpoints. A program that doesn't compile shows its errors and ends.
  private void Launch(JsonObject request, JsonObject arguments)
  {
    var program = (string?)arguments["program"];
    if (string.IsNullOrEmpty(program))
    {
      Respond(request, success: false, message: "the launch configuration has no 'program'");
      return;
    }

    program = Path.GetFullPath(program);
    _noDebug = (bool?)arguments["noDebug"] ?? false;
    _stopOnEntry = (bool?)arguments["stopOnEntry"] ?? false;
    _arguments = arguments["args"] is JsonArray given ? [.. given.Select(a => (string?)a ?? "")] : [];
    var source = File.ReadAllText(program);
    var session = DebugSession.Compile(source, program, out var diagnostics, out var warnings);
    foreach (var warning in warnings)
    {
      Output("console", Describe(warning, program, "warning"));
    }

    Respond(request);
    if (session is null)
    {
      foreach (var diagnostic in diagnostics)
      {
        Output("stderr", Describe(diagnostic, program, "error"));
      }

      SendEvent("exited", new JsonObject { ["exitCode"] = 1 });
      SendEvent("terminated");
      return;
    }

    _session = session;
    _program = program;
    if (!_noDebug)
    {
      foreach (var (file, breakpoints) in _pendingBreakpoints)
      {
        session.SetBreakpoints(file, breakpoints);
      }
    }

    StartIfReady();
  }

  private void StartIfReady()
  {
    if (_session is not { } session || !_configured || _started)
    {
      return;
    }

    _started = true;
    session.Start(new EventWriter(this, "stdout"), new EventWriter(this, "stderr"), null, _arguments,
      stop => SendEvent("stopped", new JsonObject
      {
        ["reason"] = stop.Reason,
        ["threadId"] = stop.Thread,
        ["allThreadsStopped"] = true,
      }),
      end =>
      {
        if (end.Error is { } error)
        {
          Output("stderr", Describe(error, _program ?? "", "error"));
        }

        SendEvent("exited", new JsonObject { ["exitCode"] = end.ExitCode });
        SendEvent("terminated");
      },
      _stopOnEntry && !_noDebug,
      line => Output("console", line));
  }

  // The program launched, for its errors' places.
  private string? _program;

  private void SetBreakpoints(JsonObject request, JsonObject arguments)
  {
    var path = (string?)arguments["source"]?["path"];
    var lines = arguments["breakpoints"] is JsonArray given
      ? given.Select(b => new DebugBreakpoint((int?)b?["line"] ?? 0, Text(b?["condition"]),
        Text(b?["hitCondition"]), Text(b?["logMessage"]))).ToList()
      : [];
    if (path is null)
    {
      Respond(request, body: new JsonObject { ["breakpoints"] = new JsonArray() });
      return;
    }

    // a run without debugging never stops
    _pendingBreakpoints[path] = lines;
    var verified = _noDebug || _session is null
      ? lines.Select(_ => true).ToList()
      : _session.SetBreakpoints(path, lines);
    var breakpoints = new JsonArray();
    for (var i = 0; i < lines.Count; i++)
    {
      breakpoints.Add((JsonNode)new JsonObject { ["verified"] = verified[i], ["line"] = lines[i].Line });
    }

    Respond(request, body: new JsonObject { ["breakpoints"] = breakpoints });
  }

  // A text the editor sent, null when it sent none or an empty one.
  private static string? Text(JsonNode? node) => (string?)node is { Length: > 0 } text ? text : null;

  // The program's main task and each of its tasks (one runs at a time, so
  // all are paused when one stops).
  private void Threads(JsonObject request)
  {
    var threads = new JsonArray();
    var known = _session?.Threads ?? [];
    foreach (var thread in known.Count == 0 ? [new DebugThread(1, "main")] : known)
    {
      threads.Add((JsonNode)new JsonObject { ["id"] = thread.Id, ["name"] = thread.Name });
    }

    Respond(request, body: new JsonObject { ["threads"] = threads });
  }

  // A frame's id: 1, 2, … for the thread that stopped (which evaluating
  // works in), and FrameStride × thread + 1, + 2, … for any other.
  private const int FrameStride = 100_000;

  private int FrameId(int thread, int index) =>
    thread == (_session?.StoppedThread ?? 1) ? index + 1 : thread * FrameStride + index + 1;

  // The thread and the frame's index an id stands for.
  private (int Thread, int Index) FrameOf(int id) =>
    id < FrameStride ? (_session?.StoppedThread ?? 1, id - 1) : (id / FrameStride, id % FrameStride - 1);

  private void StackTrace(JsonObject request, JsonObject arguments)
  {
    var frames = new JsonArray();
    var thread = (int?)arguments["threadId"] ?? _session?.StoppedThread ?? 1;
    var all = _session?.FramesOf(thread) ?? [];
    for (var i = 0; i < all.Count; i++)
    {
      var frame = all[i];
      frames.Add((JsonNode)new JsonObject
      {
        ["id"] = FrameId(thread, i),
        ["name"] = frame.Name,
        ["source"] = new JsonObject
        {
          ["name"] = Path.GetFileName(frame.Location.File),
          ["path"] = frame.Location.File,
        },
        ["line"] = frame.Location.Line,
        ["column"] = frame.Location.Column,
      });
    }

    Respond(request, body: new JsonObject { ["stackFrames"] = frames, ["totalFrames"] = all.Count });
  }

  private void Scopes(JsonObject request, JsonObject arguments)
  {
    var (thread, index) = FrameOf((int?)arguments["frameId"] ?? 1);
    var frames = _session?.FramesOf(thread) ?? [];
    var scopes = new JsonArray();
    if ((uint)index < (uint)frames.Count)
    {
      var locals = frames[index].Locals;
      scopes.Add((JsonNode)Scope("Locals", Reference(() => locals), expensive: false));
    }

    var globals = _session?.Globals ?? [];
    scopes.Add((JsonNode)Scope("Globals", Reference(() => globals), expensive: false));
    Respond(request, body: new JsonObject { ["scopes"] = scopes });
  }

  private static JsonObject Scope(string name, int reference, bool expensive) => new()
  {
    ["name"] = name,
    ["variablesReference"] = reference,
    ["expensive"] = expensive,
  };

  private void Variables(JsonObject request, JsonObject arguments)
  {
    var reference = (int?)arguments["variablesReference"] ?? 0;
    var variables = new JsonArray();
    Func<IReadOnlyList<DebugVariable>>? list;
    lock (_referencesLock)
    {
      _references.TryGetValue(reference, out list);
    }

    if (list is not null)
    {
      foreach (var variable in list())
      {
        variables.Add((JsonNode)new JsonObject
        {
          ["name"] = variable.Name,
          ["value"] = variable.Value,
          ["type"] = variable.Type,
          ["variablesReference"] = variable.HasChildren ? Reference(variable.Children) : 0,
        });
      }
    }

    Respond(request, body: new JsonObject { ["variables"] = variables });
  }

  private int Reference(Func<IReadOnlyList<DebugVariable>> variables)
  {
    lock (_referencesLock)
    {
      var reference = _references.Count + 1;
      _references[reference] = variables;
      return reference;
    }
  }

  // An expression from the debug console, a watch or a hover, evaluated in
  // the frame asked for (the innermost without one) on the paused program;
  // answered from the program's thread once it has run, so requests keep
  // being read meanwhile.
  private void Evaluate(JsonObject request, JsonObject arguments)
  {
    if (_session is not { } session)
    {
      Respond(request, success: false, message: "no program is running");
      return;
    }

    var expression = (string?)arguments["expression"] ?? "";
    var (thread, frame) = FrameOf((int?)arguments["frameId"] ?? 1);
    if (thread != session.StoppedThread)
    {
      Respond(request, success: false, message: "evaluate in the thread that stopped");
      return;
    }

    frame = Math.Max(0, frame);
    session.Evaluate(expression, frame, (variable, error) =>
    {
      if (variable is null)
      {
        Respond(request, success: false, message: error ?? "nothing to show");
        return;
      }

      Respond(request, body: new JsonObject
      {
        ["result"] = variable.Value,
        ["type"] = variable.Type,
        ["variablesReference"] = variable.HasChildren ? Reference(variable.Children) : 0,
      });
    });
  }

  // Lets the program go on; the references given out while it was paused
  // mean nothing after.
  private void Go(JsonObject request, Action<DebugSession> go, JsonObject? body = null)
  {
    lock (_referencesLock)
    {
      _references.Clear();
    }

    Respond(request, body: body);
    if (_session is { } session)
    {
      go(session);
    }
  }

  // A diagnostic as `file:line:col: error: message`, as the CLI's short
  // form writes it, which VS Code makes a link.
  private static string Describe(Diagnostic diagnostic, string program, string severity)
  {
    var file = diagnostic.Span.Start.File ?? program;
    return $"{file}:{diagnostic.Span.Start.Line}:{diagnostic.Span.Start.Column}: {severity}: " +
           $"{diagnostic.MessageWithHint}\n";
  }

  private void Output(string category, string text) =>
    SendEvent("output", new JsonObject { ["category"] = category, ["output"] = text });

  private void Respond(JsonObject request, bool success = true, string? message = null, JsonObject? body = null)
  {
    var response = new JsonObject
    {
      ["type"] = "response",
      ["request_seq"] = (int?)request["seq"] ?? 0,
      ["success"] = success,
      ["command"] = (string?)request["command"] ?? "",
    };
    if (message is not null)
    {
      response["message"] = message;
    }

    if (body is not null)
    {
      response["body"] = body;
    }

    Send(response);
  }

  private void SendEvent(string name, JsonObject? body = null)
  {
    var message = new JsonObject { ["type"] = "event", ["event"] = name };
    if (body is not null)
    {
      message["body"] = body;
    }

    Send(message);
  }

  // Also called from the program's thread (output, stops, its end), which may
  // still be going when the editor has gone: then there is no one to tell,
  // and an exception there would end the whole process.
  private void Send(JsonObject message)
  {
    lock (_writing)
    {
      if (_clientGone)
      {
        return;
      }

      message["seq"] = ++_seq;
      try
      {
        transport.Write(message.ToJsonString());
      }
      catch (Exception ex) when (ex is IOException or ObjectDisposedException)
      {
        _clientGone = true;
        logger.WriteLine($"[debug] the editor has gone: {ex.Message}");
      }
    }
  }

  private bool _clientGone;

  // The program's output, as output events.
  private sealed class EventWriter(DebugAdapter adapter, string category) : TextWriter
  {
    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value) => adapter.Output(category, value.ToString());

    public override void Write(string? value)
    {
      if (!string.IsNullOrEmpty(value))
      {
        adapter.Output(category, value);
      }
    }

    public override void WriteLine(string? value) => Write(value + "\n");
  }
}
