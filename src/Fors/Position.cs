namespace Fors;

// A place in a source file: its character index, and its line and column
// counted from 1. File is the module file it is in, as the loader read it;
// null for the file being compiled (or analysed) itself.
public record Position(int Index, int Line, int Column)
{
  public string? File { get; init; }

  // For code the compiler writes itself (a derive): which of its tokens
  // this is, so two such tokens at one place still have different spans,
  // as names declared there must (a declared type is found by its name's
  // span). 0 for anything written by hand.
  internal int Derived { get; init; }
}
