namespace Fors.Runtime;

// ProjectFolder is the folder the program was compiled in: its project's
// (the folder of fors.project), or its main file's; null for a program
// compiled without a file, whose project paths start from the current folder.
// Input is what the program reads (stdin from the CLI; nothing when null),
// Arguments the command-line arguments given after its file.
// The VM makes one context and passes it to every native call, so Call, the
// place of the current call, is only worked out when a native asks for it.
// Run calls a function value (a lambda, a Fors function or a native) and
// gives what it returns; Recover does the same, but gives a runtime error
// inside it back instead of ending the program.
internal sealed class NativeContext(
  TextWriter output,
  TextWriter debug,
  Func<Span> call,
  string? projectFolder = null,
  TextReader? input = null,
  IReadOnlyList<string>? arguments = null,
  FunctionCaller? caller = null,
  Func<Value, Recovered>? recoverer = null,
  Func<TaskRuntime>? tasks = null)
{
  public NativeContext(TextWriter output, TextWriter debug, Span call, string? projectFolder = null,
    TextReader? input = null, IReadOnlyList<string>? arguments = null)
    : this(output, debug, () => call, projectFolder, input, arguments)
  {
  }

  public TextWriter Output { get; } = output;

  public TextWriter Debug { get; } = debug;

  public Span Call => call();

  public string? ProjectFolder { get; } = projectFolder;

  // The main file's path as given (null without one), for paths from the
  // folder of the file a call is written in, and the configuration the
  // program was compiled in.
  public string? SourcePath { get; init; }

  public string Configuration { get; init; } = "debug";

  public TextReader? Input { get; } = input;

  public IReadOnlyList<string>? Arguments { get; } = arguments;

  // Variables `fors run` adds to the program's environment (from .env files
  // and fors.project), read when the real environment lacks a name.
  public IReadOnlyDictionary<string, string>? Environment { get; init; }

  // std.system.once's values, by key, shared by the program's tasks.
  public Dictionary<string, Value> Once { get; init; } = [];

  public Value Run(Value function, params ReadOnlySpan<Value> arguments) =>
    caller is not null
      ? caller(function, arguments)
      : throw new System.Diagnostics.UnreachableException("this context can't call functions");

  // std.tasks' side of the VM running the native.
  public TaskRuntime Tasks =>
    tasks is not null
      ? tasks()
      : throw new System.Diagnostics.UnreachableException("this context can't run tasks");

  // The same, or null for a context made without a VM (in tests).
  public TaskRuntime? TasksIfAny => tasks?.Invoke();

  public Recovered Recover(Value function) =>
    recoverer is not null
      ? recoverer(function)
      : throw new System.Diagnostics.UnreachableException("this context can't call functions");
}

// What a function called through Recover gave: its value, or (Message not
// null) the runtime error it stopped with and where: the main file's path
// as given ("" for a program without a file), or a module's in full.
internal readonly record struct Recovered(Value Value, string? Message, string File, int Line, int Column);

internal delegate Value FunctionCaller(Value function, ReadOnlySpan<Value> arguments);
