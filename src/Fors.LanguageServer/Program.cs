using Fors.LanguageServer;
using Fors.LanguageServer.Protocol;

var input = Console.OpenStandardInput();
var output = Console.OpenStandardOutput();
var transport = new MessageTransport(input, output);

// The compiler recurses over the syntax tree, so the server runs on a
// thread with a large stack, as the CLI does (only reserved, not used).
const int stackSize = 256 * 1024 * 1024;
var exitCode = 0;
var thread = new Thread(() => exitCode = new LanguageServer(transport, Console.Error).Run(), stackSize);
thread.Start();
thread.Join();
return exitCode;
