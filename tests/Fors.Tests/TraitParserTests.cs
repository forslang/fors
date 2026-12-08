using Fors.Syntax;

namespace Fors.Tests;

// Parsing traits: `trait` declarations of functions without bodies,
// `impl … for …` blocks of functions with them, constraints on type
// parameters (`[T: Show + Ordered]`) and derived traits on structs and
// enums (`struct Pos: Ordered`).
public class TraitParserTests
{
  private static (string Tree, IReadOnlyList<Diagnostic> Diagnostics) ParseWithDiagnostics(string source)
  {
    var result = Pipeline.Parse(source);
    return (Printer.Print(result.Program), result.Diagnostics);
  }

  private static string Parse(string source)
  {
    var (tree, diagnostics) = ParseWithDiagnostics(source);
    Assert.Empty(diagnostics);
    return tree;
  }

  private static (string Message, string Covered)[] Errors(string source)
  {
    var (_, diagnostics) = ParseWithDiagnostics(source);
    return [.. diagnostics.Select(d => (d.Message, source[d.Span.Start.Index..d.Span.End.Index]))];
  }

  [Theory]
  [InlineData("trait Show {\n  fn show(value: Self): string\n}", "(trait Show ((fn show ((value Self)) string)))")]
  [InlineData("trait Show { fn show(value: Self): string }", "(trait Show ((fn show ((value Self)) string)))")]
  [InlineData("trait Zero {\n  fn zero(): Self\n  fn is_zero(value: Self): bool\n}",
    "(trait Zero ((fn zero () Self) (fn is_zero ((value Self)) bool)))")]
  [InlineData("trait Log {\n  fn log(value: Self)\n}", "(trait Log ((fn log ((value Self)) none)))")]
  [InlineData("trait Empty {}", "(trait Empty ())")]
  [InlineData("trait Empty {\n}", "(trait Empty ())")]
  [InlineData("pub trait Show { fn show(value: Self): string }", "(pub trait Show ((fn show ((value Self)) string)))")]
  [InlineData("trait Show {\n  fn show(value: Self): string\n  fn shout(value: Self): string { value >> show }\n}",
    "(trait Show ((fn show ((value Self)) string) (fn shout ((value Self)) string (block (call show value)))))")]
  public void ATrait_ListsItsFunctions(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("impl Show for Point {\n  fn show(p: Point): string { \"p\" }\n}",
    "(impl Show Point ((fn show ((p Point)) string (block \"p\"))))")]
  [InlineData("impl Show for int { fn show(n: int): string { n >> string } }",
    "(impl Show int ((fn show ((n int)) string (block (call string n)))))")]
  [InlineData("impl shapes.Show for [int] {\n}", "(impl shapes.Show [int] ())")]
  [InlineData("impl Zero for Point {\n  fn zero(): Point { Point(x: 0) }\n\n  fn is_zero(p: Point): bool { p.x == 0 }\n}",
    "(impl Zero Point ((fn zero () Point (block (call Point (x: 0)))) "
    + "(fn is_zero ((p Point)) bool (block (== (. p x) 0)))))")]
  public void AnImpl_HoldsTheFunctionsWithBodies(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("fn f[T: Show](x: T) {}", "(fn f [(T Show)] ((x T)) none (block))")]
  [InlineData("fn f[T: Show + Ordered, U](x: T) {}", "(fn f [(T Show Ordered) U] ((x T)) none (block))")]
  [InlineData("fn f[T: shapes.Show](x: T) {}", "(fn f [(T shapes.Show)] ((x T)) none (block))")]
  public void ATypeParameter_MayHaveTraits(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Theory]
  [InlineData("struct Pos: Ordered { x: int }", "(struct Pos: Ordered ((x int)))")]
  [InlineData("struct Pos: Ordered + Show { x: int }", "(struct Pos: Ordered + Show ((x int)))")]
  [InlineData("struct Box[T]: Ordered { value: T }", "(struct Box [T]: Ordered ((value T)))")]
  [InlineData("enum Dir: Ordered { Up, Down }", "(enum Dir: Ordered (Up Down))")]
  [InlineData("pub enum Dir: common.Ordered { Up }", "(pub enum Dir: common.Ordered (Up))")]
  public void StructsAndEnums_MayDeriveTraits(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Fact]
  public void TraitsAndImpls_PrintAfterTheTypesAndBeforeTheFunctions()
  {
    Assert.Equal(
      "(struct P ())\n(trait T ())\n(impl T P ())\n(fn f () none (block))\n1",
      Parse("fn f() {}\nimpl T for P {}\ntrait T {}\nstruct P {}\n1"));
  }

  [Theory]
  [InlineData("trait Show { 1 }", "a trait holds only functions: 'fn name(value: Self): type'", "1")]
  [InlineData("impl Show for Point { 1 }", "an impl holds only the trait's functions", "1")]
  [InlineData("impl Show Point {}", "expected 'for' after the trait's name: impl Show for Point", "Point")]
  [InlineData("trait {}", "expected a trait name", "{")]
  [InlineData("fn f[T: ](x: T) {}", "expected a trait's name", "]")]
  [InlineData("{ trait A {} }", "traits can only be declared at the top level", "trait")]
  [InlineData("{ impl A for B {} }", "impls can only be written at the top level", "impl")]
  [InlineData("pub impl A for B {}", "'pub' goes before 'fn', 'struct', 'enum', 'trait', 'type' or 'use', or after '->' in a bind",
    "pub")]
  public void Mistakes_AreReported(string source, string message, string covered)
  {
    Assert.Equal((message, covered), Errors(source)[0]);
  }

  [Fact]
  public void TraitAndImpl_AreKeywords()
  {
    Assert.Equal(("expected identifier after '->' ('trait' is a keyword, so it can't be a name)", "trait"),
      Errors("1 -> trait")[0]);
    Assert.Equal(("expected identifier after '->' ('impl' is a keyword, so it can't be a name)", "impl"),
      Errors("1 -> impl")[0]);
  }
}
