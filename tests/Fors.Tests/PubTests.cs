using Fors.Syntax;

namespace Fors.Tests;

// `pub` marks what another file may use: `pub fn`, `pub struct` and a
// value bound with `-> pub name`.
public class PubTests
{
  private static string Printed(string source)
  {
    var parsed = Pipeline.Parse(source);
    Assert.Empty(parsed.Diagnostics);
    return Printer.Print(parsed.Program);
  }

  private static string Error(string source) => Assert.Single(Pipeline.Parse(source).Diagnostics).Message;

  [Theory]
  [InlineData("pub fn f(): int { 1 }", "(pub fn f () int (block 1))")]
  [InlineData("pub fn id[T](x: T): T { x }", "(pub fn id [T] ((x T)) T (block x))")]
  [InlineData("pub struct P { x: int }", "(pub struct P ((x int)))")]
  [InlineData("10 -> pub limit", "(-> 10 pub limit)")]
  [InlineData("10 -> pub limit: int", "(-> 10 pub limit int)")]
  [InlineData("fn f(p: common.Point): int { 1 }", "(fn f ((p common.Point)) int (block 1))")]
  [InlineData("fn f(p: [a.b.Box[int]]) { }", "(fn f ((p [a.b.Box[int]])) none (block))")]
  public void Pub_IsParsed(string source, string expected)
  {
    Assert.Equal(expected, Printed(source));
  }

  [Fact]
  public void APubDeclaration_SpansFromPub()
  {
    var function = Assert.Single(Pipeline.Parse("pub fn f() { }").Program.Functions);

    Assert.True(function.IsPublic);
    Assert.Equal(1, function.Span.Start.Column);
  }

  [Theory]
  [InlineData("5 -> pub mut x", "a pub value can't be mut")]
  [InlineData("5 -> mut pub x", "a pub value can't be mut")]
  [InlineData("pub 5", "'pub' goes before 'fn', 'struct', 'enum', 'trait', 'type' or 'use', or after '->' in a bind")]
  [InlineData("{ pub fn h() { } }", "'pub' only goes on a module's top-level names")]
  public void PubInTheWrongPlace_IsOneError(string source, string message)
  {
    Assert.Equal(message, Error(source));
  }

  [Fact]
  public void Pub_IsAKeyword()
  {
    Assert.NotEmpty(Pipeline.Parse("1 -> pub").Diagnostics);
  }
}
