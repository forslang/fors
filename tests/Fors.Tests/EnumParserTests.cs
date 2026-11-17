using Fors.Syntax;

namespace Fors.Tests;

// Parsing `enum` declarations and `>> match { … }`: cases with positional
// values separated by commas or line breaks, and arms of a pattern and a
// block, one after another or on lines of their own.
public class EnumParserTests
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

  private static string Covered(string source, Span span) => source[span.Start.Index..span.End.Index];

  private static (string Message, string Covered)[] Errors(string source)
  {
    var (_, diagnostics) = ParseWithDiagnostics(source);
    return [.. diagnostics.Select(d => (d.Message, Covered(source, d.Span)))];
  }

  [Theory]
  [InlineData("enum Color { Red, Green, Blue }", "(enum Color (Red Green Blue))")]
  [InlineData("enum Shape { Circle(int), Rect(int, int) }", "(enum Shape ((Circle int) (Rect int int)))")]
  [InlineData("enum Shape {\n  Circle(int)\n  Rect(int, int)\n}", "(enum Shape ((Circle int) (Rect int int)))")]
  [InlineData("enum A { B, }", "(enum A (B))")]
  [InlineData("enum A {}", "(enum A ())")]
  [InlineData("enum Tree { Leaf, Node(Tree, [int: string]?, fn(int): int) }",
    "(enum Tree (Leaf (Node Tree [int: string]? fn(int): int)))")]
  [InlineData("enum Result[T, E] { Ok(T), Err(E) }", "(enum Result [T E] ((Ok T) (Err E)))")]
  [InlineData("pub enum A { B }", "(pub enum A (B))")]
  public void Enums_Parse(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Fact]
  public void AnEnum_KeepsItsNameAndCaseSpans()
  {
    const string source = "pub enum Shape { Circle(int), Empty }";
    var declaration = Assert.Single(Pipeline.Parse(source).Program.Enums);

    Assert.Equal("Shape", Covered(source, declaration.NameSpan));
    Assert.Equal(source, Covered(source, declaration.Span));
    Assert.Equal(["Circle", "Empty"], declaration.Cases.Select(c => Covered(source, c.NameSpan)));
    Assert.Equal(["Circle(int)", "Empty"], declaration.Cases.Select(c => Covered(source, c.Span)));
  }

  [Fact]
  public void Enums_ComeAfterStructsWhenPrinted()
  {
    Assert.Equal("(struct P ())\n(enum A (B))\n(fn f () none (block))",
      Parse("fn f() {}\nenum A { B }\nstruct P {}"));
  }

  [Theory]
  [InlineData("enum A { B() }", "a case without values has no parentheses: write 'B'", "()")]
  [InlineData("enum A { B C }", "expected ',' or a new line after a case", "C")]
  [InlineData("enum A { B(int }", "expected ')'", "}")]
  [InlineData("enum { B }", "expected an enum name", "{")]
  [InlineData("enum A B", "expected '{' after the enum's name", "B")]
  [InlineData("enum A { 1 }", "expected a case name", "1")]
  [InlineData("fn f() { enum A { B } }", "enums can only be declared at the top level", "enum")]
  [InlineData("pub 5", "'pub' goes before 'fn', 'struct', 'enum', 'trait', 'type' or 'use', or after '->' in a bind", "pub")]
  public void BrokenEnums_AreReportedOnce(string source, string message, string covered)
  {
    Assert.Equal([(message, covered)], Errors(source));
  }

  [Theory]
  [InlineData("s >> match { Circle(r) { r } Empty { 0 } }", "(match s ((Circle r) (block r)) (Empty (block 0)))")]
  [InlineData("s >> match {\n  Circle(r) { r }\n  Empty { 0 }\n}", "(match s ((Circle r) (block r)) (Empty (block 0)))")]
  [InlineData("s >> match {\n\n  Rect(w, _) {\n    w\n  }\n\n}", "(match s ((Rect w _) (block w)))")]
  [InlineData("s >> match { }", "(match s)")]
  [InlineData("n >> match { 0 { 1 } -5 { 2 } _ { 3 } }", "(match n (0 (block 1)) (-5 (block 2)) (_ (block 3)))")]
  [InlineData("t >> match { \"a\" { 1 } true { 2 } false { 3 } none { 4 } other { other } }",
    "(match t (\"a\" (block 1)) (true (block 2)) (false (block 3)) (none (block 4)) (other (block other)))")]
  [InlineData("r >> match { Ok(Circle(r)) { r } Err(_) { 0 } }",
    "(match r ((Ok (Circle r)) (block r)) ((Err _) (block 0)))")]
  [InlineData("s >> match { shapes.Circle(r) { r } }", "(match s ((shapes.Circle r) (block r)))")]
  [InlineData("s >> match { Rect(\n  w,\n  h,\n) { w } }", "(match s ((Rect w h) (block w)))")]
  public void Matches_Parse(string source, string expected)
  {
    Assert.Equal(expected, Parse(source));
  }

  [Fact]
  public void AMatch_IsAPipeStage_ThatCanBeBoundAndPipedOn()
  {
    Assert.Equal("(-> (call print (match x (_ (block 1)))) y)", Parse("x >> match { _ { 1 } } >> print -> y"));
    Assert.Equal("(?>> x (match _ (_ (block 1))))", Parse("x ?>> match { _ { 1 } }"));
  }

  [Fact]
  public void AMatch_SpansFromItsValueToItsBrace()
  {
    const string source = "x >> match {\n  _ { 1 }\n}";
    var statement = Assert.IsType<ExpressionStatement>(Assert.Single(Pipeline.Parse(source).Program.Statements));
    var match = Assert.IsType<MatchExpression>(statement.Expression);

    Assert.Equal(source, Covered(source, match.Span));
    Assert.Equal("_ { 1 }", Covered(source, Assert.Single(match.Arms).Span));
  }

  [Fact]
  public void APattern_KeepsItsSpans()
  {
    const string source = "x >> match { shapes.Rect(w, -1) { w } }";
    var statement = Assert.IsType<ExpressionStatement>(Assert.Single(Pipeline.Parse(source).Program.Statements));
    var pattern = Assert.IsType<CasePattern>(Assert.Single(Assert.IsType<MatchExpression>(statement.Expression).Arms)
      .Pattern);

    Assert.Equal("shapes.Rect(w, -1)", Covered(source, pattern.Span));
    Assert.Equal("shapes.Rect", Covered(source, pattern.NameSpan));
    Assert.Equal(["w", "-1"], pattern.Arguments!.Select(p => Covered(source, p.Span)));
  }

  [Theory]
  [InlineData("match { _ { 1 } }", "`match` follows a pipe: write `x >> match { … }`", "match")]
  [InlineData("x >> match _ { 1 }", "expected '{' after 'match'", "_")]
  [InlineData("x >> match { 1 + 2 }", "expected '{'", "+")]
  [InlineData("x >> match { _ { 1 }", "expected '}' to end the match", "")]
  [InlineData("x >> match { [1] { 1 } }", "expected a pattern: a case, a literal, a name or '_'", "[")]
  [InlineData("x >> match { \"a{x}\" { 1 } }", "expected a pattern: a case, a literal, a name or '_'", "\"a{")]
  [InlineData("x >> match { a.b { 1 } }", "'b' isn't a case: cases start with a capital letter", "a.b")]
  public void BrokenMatches_AreReportedOnce(string source, string message, string covered)
  {
    Assert.Equal([(message, covered)], Errors(source));
  }

  [Fact]
  public void ABrokenArm_DoesntSwallowTheNextLine()
  {
    var (tree, diagnostics) = ParseWithDiagnostics("x >> match { [ { 1 } }\n5 -> y");

    Assert.Single(diagnostics);
    Assert.EndsWith("(-> 5 y)", tree);
  }
}
