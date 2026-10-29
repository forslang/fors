using Fors.LanguageServer;
using Fors.LanguageServer.Protocol;

var input = Console.OpenStandardInput();
var output = Console.OpenStandardOutput();
var transport = new MessageTransport(input, output);

return new LanguageServer(transport, Console.Error).Run();
