using Fors.LanguageServer;
using Fors.LanguageServer.Protocol;

var input = Console.OpenStandardInput();
var output = Console.OpenStandardOutput();
var transport = new MessageTransport(input, output);

// The compiler recurses over the syntax tree, so the server runs on a
// thread with a large stack, as the CLI does (only reserved, not used).
const int stackSize = 256 * 1024 * 1024;
var exitCode = 0;
// `--debug-adapter`: the Debug Adapter Protocol, for VS Code's debugger,
// over the same framing (see Debugging.DebugAdapter)
var thread = new Thread(() => exitCode = args.Contains("--debug-adapter")
  ? new Fors.LanguageServer.Debugging.DebugAdapter(transport, Console.Error).Run()
  : new LanguageServer(transport, Console.Error).Run(), stackSize);
thread.Start();
thread.Join();
return exitCode;
