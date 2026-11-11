namespace Fors.Runtime;

// The prelude's Result, for natives that give one. The shapes are those the
// compiler makes from `enum Result[T, E] { Ok(T), Err(E) }` in
// Std/prelude.fors (a test checks), so the values compare equal and match.
internal static class Results
{
  public static readonly EnumCaseShape OkShape = new("Result", "Ok", 0, 1);

  public static readonly EnumCaseShape ErrShape = new("Result", "Err", 1, 1);

  public static Value Ok(Value value) => Value.Variant(OkShape, [value]);

  public static Value Err(Value error) => Value.Variant(ErrShape, [error]);
}

// Thrown by `exit` to stop the program; the VM catches it and keeps the code.
internal sealed class ProgramExit(int code) : Exception
{
  public int Code { get; } = code;
}
