import { ChildProcess, spawn } from "node:child_process";
import { DebugAdapter, DebugProtocolMessage, Event, EventEmitter } from "vscode";

// lldb-dap, run behind the extension rather than by VS Code, so its
// messages can be adjusted on the way:
//
// - lldb's warnings (about the system's libraries, say, which a Fors program
//   can do nothing about) would each be a notification, and go to the debug
//   console instead. Errors still are notifications.
// - The call stack ends at the program's last Fors frame (main, or a task's
//   function): the runtime's frames below it (starting the thread) are left
//   out, and its frames between Fors frames are shown faded.
// - A step that starts in the program's code stops only in the program's
//   code, never in the standard library's (functions named
//   std.<module>.<name>, see the compiler's LlvmEmitter.Debug) or the
//   runtime's: stepping into a std function already goes through it (the
//   lldb script sets that), and a step that returns into one steps on to
//   the program's code, such as a lambda's next call or the code after the
//   call; past the program's last line it runs to the end.
// - Breakpoints' conditions, hit conditions and log messages, in a Fors
//   file or on a function, are Fors, which lldb doesn't read: they are taken
//   off before lldb-dap sees them, and given to the lldb script's callback
//   for the breakpoint (fors_lldb.stop_when), which evaluates them in the
//   paused program and keeps it running when it shouldn't stop.
// - Watches, hovers and the debug console's input are Fors too: a path of
//   names (`health.status`) goes to lldb-dap, which gives its parts to
//   expand, and anything else (or a path lldb-dap can't read) goes to the
//   lldb script's `fors` command. In the debug console, input that starts
//   with lldb's command rather than a variable's name runs as the command,
//   and a backtick before it always does.
export class LldbDap implements DebugAdapter {
  private readonly sent = new EventEmitter<DebugProtocolMessage>();
  readonly onDidSendMessage: Event<DebugProtocolMessage> = this.sent.event;
  private readonly process: ChildProcess;
  private buffer = Buffer.alloc(0);
  private terminated = false;

  // The stackTrace requests VS Code sent, by number, which go to lldb-dap
  // for the whole stack (up to WHOLE_STACK frames) to be cut.
  private readonly stackRequests = new Map<number, Asked>();

  // For each thread, the name of the frame it last stopped in, as VS Code
  // was shown it, and the step VS Code asked for, if it started in the
  // program's code.
  private readonly topFrame = new Map<number, string>();
  private readonly stepping = new Map<number, string>();

  // The relay's own requests to lldb-dap, by number (from OWN_REQUESTS, far
  // from VS Code's), waiting for their responses.
  private ownSeq = OWN_REQUESTS;
  private readonly waiting = new Map<number, (response: any) => void>();

  // While a step goes on through the standard library: the thread, and
  // what is waiting for its next stop.
  private held: { threadId: number; resolve: (stop: any) => void } | undefined;

  // The Fors conditions of the breakpoints VS Code set, by the request's
  // number, until lldb-dap answers with the breakpoints' numbers.
  private readonly conditions = new Map<number, (ForsCondition | undefined)[]>();

  constructor(command: string) {
    this.process = spawn(command, [], { stdio: ["pipe", "pipe", "ignore"] });
    this.process.stdout?.on("data", (data: Buffer) => this.read(data));
    this.process.on("error", (error) => this.output("important", `lldb-dap could not start: ${error.message}\n`));
    // the session ends if lldb-dap does without saying so
    this.process.on("exit", () => {
      if (!this.terminated) {
        this.terminated = true;
        this.sent.fire({ type: "event", event: "terminated", seq: 0 } as DebugProtocolMessage);
      }
    });
  }

  handleMessage(message: DebugProtocolMessage): void {
    const request = message as any;
    if (request?.type === "request") {
      const threadId = request.arguments?.threadId;
      switch (request.command) {
        case "stackTrace":
          this.stackRequests.set(request.seq, {
            threadId,
            startFrame: request.arguments?.startFrame ?? 0,
            levels: request.arguments?.levels ?? 0,
          });
          this.write({ ...request, arguments: { ...request.arguments, startFrame: 0, levels: WHOLE_STACK } });
          return;
        case "next":
        case "stepIn":
        case "stepOut":
          if (isLibrary(this.topFrame.get(threadId))) {
            this.stepping.delete(threadId);
          } else {
            this.stepping.set(threadId, request.command);
          }
          break;
        case "continue":
        case "pause":
          this.stepping.clear();
          break;
        case "evaluate":
          if (this.evaluate(request)) {
            return;
          }
          break;
        case "setBreakpoints":
        case "setFunctionBreakpoints": {
          const path: unknown = request.arguments?.source?.path;
          const breakpoints: any[] | undefined = request.arguments?.breakpoints;
          if (
            Array.isArray(breakpoints) &&
            (request.command === "setFunctionBreakpoints" || (typeof path === "string" && path.endsWith(".fors")))
          ) {
            this.conditions.set(request.seq, breakpoints.map(forsCondition));
            this.write({ ...request, arguments: { ...request.arguments, breakpoints: breakpoints.map(withoutConditions) } });
            return;
          }
          break;
        }
      }
    }

    this.write(message);
  }

  dispose(): void {
    this.process.kill();
    this.sent.dispose();
  }

  private write(message: unknown) {
    const text = Buffer.from(JSON.stringify(message), "utf8");
    this.process.stdin?.write(`Content-Length: ${text.length}\r\n\r\n`);
    this.process.stdin?.write(text);
  }

  // A request of the relay's own, and lldb-dap's response.
  private request(command: string, args: unknown): Promise<any> {
    const seq = this.ownSeq++;
    return new Promise((resolve) => {
      this.waiting.set(seq, resolve);
      this.write({ seq, type: "request", command, arguments: args });
    });
  }

  // Messages are a Content-Length header and that many bytes of JSON.
  private read(data: Buffer) {
    this.buffer = Buffer.concat([this.buffer, data]);
    while (true) {
      const end = this.buffer.indexOf("\r\n\r\n");
      if (end < 0) {
        return;
      }

      const length = /Content-Length:\s*(\d+)/i.exec(this.buffer.subarray(0, end).toString("ascii"));
      if (!length) {
        // not a header: drop it, as lldb-dap never sends one
        this.buffer = this.buffer.subarray(end + 4);
        continue;
      }

      const start = end + 4;
      const size = Number(length[1]);
      if (this.buffer.length < start + size) {
        return;
      }

      const message = JSON.parse(this.buffer.subarray(start, start + size).toString("utf8"));
      this.buffer = this.buffer.subarray(start + size);
      this.received(message);
    }
  }

  private received(message: any) {
    if (this.held && message?.type === "event") {
      const { threadId, resolve } = this.held;
      const stopsIt =
        (message.event === "stopped" && (message.body?.threadId === threadId || message.body?.allThreadsStopped)) ||
        message.event === "exited" ||
        message.event === "terminated";
      if (stopsIt) {
        this.held = undefined;
        resolve(message);
        if (message.event === "stopped") {
          return;
        }
        // the program's end goes on to VS Code as it comes
      }
    }

    if (message?.type === "response" && this.waiting.has(message.request_seq)) {
      const resolve = this.waiting.get(message.request_seq)!;
      this.waiting.delete(message.request_seq);
      resolve(message);
      return;
    }

    if (message?.type === "response" && this.conditions.has(message.request_seq)) {
      const conditions = this.conditions.get(message.request_seq)!;
      this.conditions.delete(message.request_seq);
      this.attach(message, conditions);
    }

    if (message?.type === "response" && message.command === "stackTrace" && this.stackRequests.has(message.request_seq)) {
      const asked = this.stackRequests.get(message.request_seq)!;
      this.stackRequests.delete(message.request_seq);
      this.sent.fire(this.cut(message, asked));
      return;
    }

    if (message?.type === "event" && message.event === "stopped" && message.body?.reason === "step") {
      const threadId = message.body.threadId;
      const step = this.stepping.get(threadId);
      if (step) {
        void this.stepToProgram(message, threadId, step);
        return;
      }
    }

    this.terminated ||= message?.type === "event" && message.event === "terminated";
    this.sent.fire(adjust(message));
  }

  // A step that started in the program's code and stopped elsewhere goes
  // on until it is back in the program's code (or a breakpoint, or the
  // program's end, stops it), then VS Code is told: in the standard
  // library's code a step out steps out again (to the code that called
  // it), another step steps in (to the program's lambda it calls next, or
  // back to its caller); in the runtime's code it steps out to the Fors
  // code below, and past the program's last line it runs to the end.
  private async stepToProgram(stopped: any, threadId: number, step: string) {
    let current = stopped;
    for (let steps = 0; steps < MOST_STEPS; steps++) {
      const trace = await this.request("stackTrace", { threadId, startFrame: 0, levels: WHOLE_STACK });
      const frames: any[] = trace?.body?.stackFrames ?? [];
      const top = frames[0];
      if (!trace?.success || !top || (isForsFrame(top) && !isLibrary(top.name))) {
        break;
      }

      const command = isLibrary(top.name)
        ? step === "stepOut"
          ? "stepOut"
          : "stepIn"
        : frames.some(isForsFrame)
          ? "stepOut"
          : "continue";
      const next = this.nextStop(threadId);
      await this.request(command, { threadId });
      current = await next;
      if (current?.event !== "stopped") {
        // the program ended, which VS Code is told of as lldb-dap tells it
        this.stepping.delete(threadId);
        return;
      }

      if (current.body?.reason !== "step") {
        break;
      }
    }

    this.stepping.delete(threadId);
    this.sent.fire(adjust(current));
  }

  // A watch's, a hover's or the debug console's expression, evaluated as
  // Fors and answered to VS Code here; false for one lldb-dap answers as it
  // is (a command after a backtick, or with no paused frame).
  private evaluate(request: any): boolean {
    const expression: unknown = request.arguments?.expression;
    const context: unknown = request.arguments?.context;
    const frameId: unknown = request.arguments?.frameId;
    if (typeof expression !== "string" || typeof frameId !== "number" || expression.startsWith("`")) {
      return false;
    }

    const console = context === "repl";
    void (async () => {
      let answer: any;
      if (!console && NAME_PATH.test(expression.trim())) {
        answer = await this.request("evaluate", { ...request.arguments, expression: expression.trim() });
      }

      if (!answer?.success) {
        const hex = Buffer.from(expression, "utf8").toString("hex");
        answer = await this.request("evaluate", {
          expression: `\`fors ${console ? "-r" : "-x"} ${hex}`,
          context: "repl",
          frameId,
        });
        const result: unknown = answer?.body?.result;
        if (answer?.success && typeof result === "string") {
          // the command's error is the evaluation's
          const error = /^error: (.*)$/s.exec(result.trimEnd());
          answer = error
            ? { ...answer, success: false, message: error[1], body: { error: { id: 0, format: error[1] } } }
            : { ...answer, body: { ...answer.body, result: result.replace(/\n$/, "") } };
        }
      }

      this.sent.fire({ ...answer, seq: 0, request_seq: request.seq, command: "evaluate" } as DebugProtocolMessage);
    })();
    return true;
  }

  // Each breakpoint lldb-dap made gets the lldb script's callback with its
  // Fors conditions, or loses one it had. The commands go to lldb-dap
  // before VS Code hears of the breakpoints, so they are in place before it
  // starts the program; their answers are dropped.
  private attach(response: any, conditions: (ForsCondition | undefined)[]) {
    const breakpoints: any[] = response.success ? (response.body?.breakpoints ?? []) : [];
    breakpoints.forEach((breakpoint, index) => {
      if (typeof breakpoint?.id !== "number") {
        return;
      }

      const condition = conditions[index];
      if (!condition) {
        void this.request("evaluate", { expression: `\`breakpoint command delete ${breakpoint.id}`, context: "repl" });
        return;
      }

      // a hit condition counts afresh each time breakpoints are set
      const values = { ...condition, key: condition.hits === undefined ? undefined : `${response.request_seq}.${index}` };
      const options = Object.entries(values)
        .filter(([, value]) => value !== undefined)
        .map(([key, value]) => `-k ${key} -v x${Buffer.from(value!, "utf8").toString("hex")}`)
        .join(" ");
      void this.request("evaluate", {
        expression: `\`breakpoint command add -F fors_lldb.stop_when ${options} ${breakpoint.id}`,
        context: "repl",
      });
    });
  }

  // The next stop of the thread, held back from VS Code, or the program's
  // end; other messages go on as they come.
  private nextStop(threadId: number): Promise<any> {
    return new Promise((resolve) => (this.held = { threadId, resolve }));
  }

  // The whole stack cut after its last Fors frame, the runtime's frames
  // between Fors frames faded, then the part VS Code asked for.
  private cut(response: any, asked: Asked): any {
    const frames: any[] = response.body?.stackFrames ?? [];
    if (!response.success) {
      return response;
    }

    const whole = (response.body?.totalFrames ?? frames.length) <= frames.length;
    let last = frames.length - 1;
    while (last >= 0 && !isForsFrame(frames[last])) {
      last--;
    }

    const kept =
      whole && last >= 0
        ? frames
            .slice(0, last + 1)
            .map((frame) => (isForsFrame(frame) ? frame : { ...frame, presentationHint: "subtle" }))
        : frames;
    if (asked.threadId !== undefined && kept.length > 0) {
      this.topFrame.set(asked.threadId, kept[0].name);
    }

    const end = asked.levels > 0 ? asked.startFrame + asked.levels : undefined;
    return {
      ...response,
      body: {
        ...response.body,
        stackFrames: kept.slice(asked.startFrame, end),
        totalFrames: whole && last >= 0 ? kept.length : response.body?.totalFrames,
      },
    };
  }

  private output(category: string, output: string) {
    this.sent.fire({ type: "event", event: "output", seq: 0, body: { category, output } } as DebugProtocolMessage);
  }
}

// A breakpoint's condition, hit condition and log message, in Fors.
interface ForsCondition {
  condition?: string;
  hits?: string;
  log?: string;
}

function forsCondition(breakpoint: any): ForsCondition | undefined {
  const given = (value: unknown) => (typeof value === "string" && value.trim() !== "" ? value : undefined);
  const condition = { condition: given(breakpoint?.condition), hits: given(breakpoint?.hitCondition), log: given(breakpoint?.logMessage) };
  return condition.condition || condition.hits || condition.log ? condition : undefined;
}

function withoutConditions(breakpoint: any): any {
  const { condition: _condition, hitCondition: _hits, logMessage: _log, ...rest } = breakpoint ?? {};
  return rest;
}

// What VS Code asked a stackTrace for.
interface Asked {
  threadId: number | undefined;
  startFrame: number;
  levels: number;
}

// How many frames of a stack are fetched to cut it; a deeper one (a deep
// recursion) is passed on as it is.
const WHOLE_STACK = 2000;

// How many steps a step through the standard library takes at most before
// it stops there anyway.
const MOST_STEPS = 500;

// A variable and its fields by name, which lldb-dap reads with their parts.
const NAME_PATH = /^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*$/;

// The relay's own requests' numbers start here, far from VS Code's.
const OWN_REQUESTS = 1_000_000_000;

function isLibrary(name: string | undefined): boolean {
  return name?.startsWith("std.") ?? false;
}

function isForsFrame(frame: any): boolean {
  return typeof frame?.source?.path === "string" && frame.source.path.endsWith(".fors");
}

// A warning shown as important goes to the console.
function adjust(message: any): DebugProtocolMessage {
  if (
    message?.type === "event" &&
    message.event === "output" &&
    message.body?.category === "important" &&
    typeof message.body.output === "string" &&
    message.body.output.trimStart().startsWith("warning:")
  ) {
    return { ...message, body: { ...message.body, category: "console" } };
  }

  return message;
}
