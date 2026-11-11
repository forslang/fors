namespace Fors.Tests;

// A function's body gives its value, so with a declared return type (other
// than none) the body's value must fit it, as a `return`'s value must: a
// wrong value is reported at the value, a body ending without one at its
// closing brace, both with the declared type as a related place. A body
// whose value is dropped (no return type, or `: none`) is never checked.
public class ReturnTypeTests
{
  private static string Covered(string source, Span span) => source[span.Start.Index..span.End.Index];

  private static (string Message, string Covered)[] Errors(string source) =>
    [.. Pipeline.Compile(source).Diagnostics.Select(d => (d.MessageWithHint, Covered(source, d.Span)))];

  private static Diagnostic Single(string source) => Assert.Single(Pipeline.Compile(source).Diagnostics);

  [Theory]
  [InlineData("fn f(): string { 5 }", "expected string, found int", "5")]
  [InlineData("fn f(): int { \"a\" ++ \"b\" }", "expected int, found string", "\"a\" ++ \"b\"")]
  [InlineData("fn f(): int {\n  1 -> x\n  x >> string\n}", "expected int, found string", "x >> string")]
  [InlineData("fn f(): int { { { \"deep\" } } }", "expected int, found string", "\"deep\"")]
  [InlineData("fn f(): [int] { [\"a\"] }", "expected [int], found [string]", "[\"a\"]")]
  [InlineData("fn f(): int { [1] >> get(0) }", "expected int, found int?", "[1] >> get(0)")]
  [InlineData("fn f(): int { if true { 1 } }", "expected int, found int?", "if true { 1 }")]
  [InlineData("fn f(): never { 1 }", "expected never, found int", "1")]
  [InlineData("fn f[T](x: T): T { 5 }", "expected T, found int", "5")]
  public void AValueOfTheWrongType_IsAnError_AtTheValue(string function, string message, string covered)
  {
    Assert.Equal([(message, covered)], Errors(function + "\nf -> g"));
  }

  [Fact]
  public void AWrongValue_PointsAtTheDeclaredType()
  {
    const string source = "fn name(): string { 5 }\nname -> g";
    var error = Single(source);

    var label = Assert.Single(error.RelatedLabels);
    Assert.Equal("string", Covered(source, label.Span));
    Assert.Equal("'name' returns string", label.Text);
  }

  [Theory]
  [InlineData("fn f(): int {\n  5 -> x\n}")]
  [InlineData("fn f(): int {}")]
  [InlineData("fn f(): int {\n  0 -> mut i\n  while i < 3 { i + 1 => i }\n}")]
  public void ABodyEndingWithoutAValue_IsAnError_AtItsBrace(string function)
  {
    var source = function + "\nf -> g";
    var error = Single(source);

    Assert.Equal("'f' returns int, but its body ends without a value (end it with a value, or 'return' one)",
      error.MessageWithHint);
    Assert.Equal("}", Covered(source, error.Span));
    Assert.Equal("int", Covered(source, Assert.Single(error.RelatedLabels).Span));
  }

  [Theory]
  [InlineData("fn f() { 5 }")]
  [InlineData("fn f(): none { 5 }")]
  [InlineData("fn f(): none {}")]
  [InlineData("fn f(): int { 5 }")]
  [InlineData("fn f(): int? { none }")]
  [InlineData("fn f(): int? { if true { 1 } }")]
  [InlineData("fn f(): int { return 1 }")]
  [InlineData("fn f(): int {\n  if true { return 1 }\n  2\n}")]
  [InlineData("fn f(): int { \"not yet\" >> todo }")]
  [InlineData("fn f(): never { 1 >> exit }")]
  [InlineData("fn f(): int { [1] >> get(0) ?? 0 }")]
  [InlineData("fn f(): int {\n  none -> mut v\n  v\n}")]
  [InlineData("fn f[T](x: T): T { x }")]
  [InlineData("fn f[T](xs: [T]): [T] { [] }")]
  [InlineData("fn f(): Result[int, string] { Ok(1) }")]
  [InlineData("fn f(): fn(int): int { fn(x) { x * 2 } }")]
  public void AFittingBody_IsFine(string function)
  {
    Assert.Empty(Errors(function + "\nf -> g"));
  }

  [Fact]
  public void ALambdasDeclaredReturnType_IsChecked()
  {
    const string source = "fn(x: int): string { x } -> f\nf(1) >> print";
    var error = Single(source);

    Assert.Equal("expected string, found int", error.Message);
    Assert.Equal("x", Covered(source, error.Span));
    Assert.Equal("the lambda returns string", Assert.Single(error.RelatedLabels).Text);
  }

  [Fact]
  public void ALambdaWithoutAReturnType_TakesItsBodysValue()
  {
    Assert.Empty(Errors("fn(x: int) { x >> string } -> f\nf(1) >> print"));
  }

  [Fact]
  public void AWrongReturnAndAWrongValue_AreBothReported()
  {
    const string source = "fn f(): int {\n  if true { return \"a\" }\n  \"b\"\n}\nf -> g";

    Assert.Equal([("expected int, found string", "\"a\""), ("expected int, found string", "\"b\"")], Errors(source));
  }

  [Fact]
  public void AWrongBody_StopsTheProgram()
  {
    var output = new StringWriter();
    var errors = Pipeline.Run("fn f(): int { \"x\" }\nf() >> print", output);

    Assert.Single(errors);
    Assert.Equal("", output.ToString());
  }
}
