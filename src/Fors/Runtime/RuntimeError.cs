namespace Fors.Runtime;

internal class RuntimeError : Exception
{
  // Where it happened, when that was worked out already: an error from
  // another task, passed on to the one waiting for it. Null means the
  // current instruction.
  public Span? At { get; init; }

  public RuntimeError() : base()
  {
  }

  public RuntimeError(string? message) : base(message)
  {
  }

  public RuntimeError(string? message, Exception? innerException) : base(message, innerException)
  {
  }
}

// A failed `assert` or `assert_eq`: a runtime error that also keeps the two
// values compared, as print shows them, for `fors test` to show side by side.
internal sealed class AssertionFailure(string message, string? expected = null, string? actual = null)
  : RuntimeError(message)
{
  public string? Expected { get; } = expected;

  public string? Actual { get; } = actual;
}
