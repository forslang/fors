namespace Fors.Runtime;

// ProjectFolder is the folder the program was compiled in: its project's
// (the folder of fors.project), or its main file's; null for a program
// compiled without a file, whose project paths start from the current folder.
// Input is what the program reads (stdin from the CLI; nothing when null),
// Arguments the command-line arguments given after its file.
// The VM makes one context and passes it to every native call, so Call, the
// place of the current call, is only worked out when a native asks for it.
internal sealed class NativeContext(
  TextWriter output,
  TextWriter debug,
  Func<Span> call,
  string? projectFolder = null,
  TextReader? input = null,
  IReadOnlyList<string>? arguments = null)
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

  public TextReader? Input { get; } = input;

  public IReadOnlyList<string>? Arguments { get; } = arguments;
}
