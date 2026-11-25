using Fors.Cli;
using Fors.Cli.Commands;

Console.OutputEncoding = System.Text.Encoding.UTF8;

// comptime results are kept between builds, next to native builds' caches
Fors.Pipeline.ComptimeCacheFolder = Path.Combine(NativeBuild.CacheRoot(), "comptime");

// The compiler and the VM recurse over the syntax tree and over values
// nested in values (a linked list as an enum), so they run on a thread
// with a large stack rather than the main thread's 1 to 8 MB. It is only
// reserved; what isn't used costs nothing.
const int stackSize = 256 * 1024 * 1024;
var exitCode = 0;
var thread = new Thread(() => exitCode = Run(args), stackSize);
thread.Start();
thread.Join();
return exitCode;

static int Run(string[] args)
{
  var root = new ForsCommand();

  var parsed = root.Parse(args);
  var errors = ForsCommand.UsageErrors(parsed);
  if (errors.Count > 0)
  {
    ConsoleWriter.WriteParseErrors(errors);
    return ExitCode.Usage;
  }

  return parsed.Invoke();
}
