import { ChildProcess, spawn } from "node:child_process";
import { DebugAdapter, DebugProtocolMessage, Event, EventEmitter } from "vscode";

// lldb-dap, run behind the extension rather than by VS Code, so its
// messages can be adjusted on the way: lldb's warnings (about the system's
// libraries, say, which a Fors program can do nothing about) would each be
// a notification, and go to the debug console instead. Errors still are.
export class LldbDap implements DebugAdapter {
  private readonly sent = new EventEmitter<DebugProtocolMessage>();
  readonly onDidSendMessage: Event<DebugProtocolMessage> = this.sent.event;
  private readonly process: ChildProcess;
  private buffer = Buffer.alloc(0);
  private terminated = false;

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
    const text = Buffer.from(JSON.stringify(message), "utf8");
    this.process.stdin?.write(`Content-Length: ${text.length}\r\n\r\n`);
    this.process.stdin?.write(text);
  }

  dispose(): void {
    this.process.kill();
    this.sent.dispose();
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
      this.terminated ||= message?.type === "event" && message.event === "terminated";
      this.sent.fire(adjust(message));
    }
  }

  private output(category: string, output: string) {
    this.sent.fire({ type: "event", event: "output", seq: 0, body: { category, output } } as DebugProtocolMessage);
  }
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
