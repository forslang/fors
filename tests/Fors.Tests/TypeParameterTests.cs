using Fors.Syntax;

namespace Fors.Tests;

// Type parameters on function declarations, fn map[T, U](…): parser
// groundwork for generic functions. The list comes right after the name,
// lambdas don't take one yet, and everything after the parser ignores it,
// so a generic function compiles and runs like any other.
public class TypeParameterTests
{
  private static (string Tree, IReadOnlyList<Diagnostic> Diagnostics) Parse(string source)
  {
    var result = Pipeline.Parse(source);
    return (Printer.Print(result.Program), result.Diagnostics);
  }

  private static FunctionDeclaration ParseFunction(string source)
  {
    var result = Pipeline.Parse(source);
    Assert.Empty(result.Diagnostics);
    return Assert.Single(result.Program.Functions);
  }

  private static Diagnostic ParseError(string source) => Assert.Single(Pipeline.Parse(source).Diagnostics);

  private static string Covered(string source, Span span) => source[span.Start.Index..span.End.Index];

  private static (string Output, IReadOnlyList<Diagnostic> Diagnostics) RunWithDiagnostics(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output);
    return (output.ToString(), diagnostics);
  }

  private static string Run(string source)
  {
    var (output, diagnostics) = RunWithDiagnostics(source);
    Assert.Empty(diagnostics);
    return output;
  }

  // The tree

  [Theory]
  [InlineData("fn id[T](x: T): T { x }", "(fn id [T] ((x T)) T (block x))")]
  [InlineData("fn pair[K, V](k: K, v: V) {}", "(fn pair [K V] ((k K) (v V)) none (block))")]
  [InlineData("fn f[A, B, C]() {}", "(fn f [A B C] () none (block))")]
  [InlineData(
    "fn map[T, U](items: [T], run: fn(T): U): [U] { [] }",
    "(fn map [T U] ((items [T]) (run fn(T): U)) [U] (block (list)))")]
  [InlineData("fn keys[K, V](m: [K: V]): [K] { [] }", "(fn keys [K V] ((m [K: V])) [K] (block (list)))")]
  [InlineData("fn f[T,](x: T) {}", "(fn f [T] ((x T)) none (block))")]
  [InlineData("fn f[T, U,](x: T) {}", "(fn f [T U] ((x T)) none (block))")]
  [InlineData("fn f[item_type](x: item_type) {}", "(fn f [item_type] ((x item_type)) none (block))")]
  public void TypeParameters_PrintAfterTheName(string source, string expected)
  {
    var (tree, diagnostics) = Parse(source);

    Assert.Empty(diagnostics);
    Assert.Equal(expected, tree);
  }

  // Without a list, a function prints exactly as before.
  [Theory]
  [InlineData("fn f(x: int) {}", "(fn f ((x int)) none (block))")]
  [InlineData("fn f() {}", "(fn f () none (block))")]
  [InlineData("fn f(xs: [int]): [int] { xs }", "(fn f ((xs [int])) [int] (block xs))")]
  public void WithoutTypeParameters_NothingChanges(string source, string expected)
  {
    var function = ParseFunction(source);

    Assert.Empty(function.TypeParameters);
    Assert.Equal(expected, Printer.Print(function));
  }

  [Fact]
  public void TypeParameters_KeepTheirOrder()
  {
    var function = ParseFunction("fn f[U, T, V]() {}");

    Assert.Equal(["U", "T", "V"], function.TypeParameters.Select(p => p.Name));
  }

  // Newlines inside [ don't count, so the list may span several lines.
  [Theory]
  [InlineData("fn f[\n  T,\n  U\n](x: T) {}")]
  [InlineData("fn f[\n  T,\n  U,\n](x: T) {}")]
  [InlineData("fn f[T,\n  U](x: T) {}")]
  [InlineData("fn f[\r\n  T,\r\n  U\r\n](x: T) {}")]
  [InlineData("fn f[\n  T, # the items\n  U  # the results\n](x: T) {}")]
  public void TheList_CanSpanSeveralLines(string source)
  {
    var (tree, diagnostics) = Parse(source);

    Assert.Empty(diagnostics);
    Assert.Equal("(fn f [T U] ((x T)) none (block))", tree);
  }

  // An empty list is accepted and means the same as no list.
  [Fact]
  public void AnEmptyList_IsAccepted()
  {
    var function = ParseFunction("fn f[](x: int) {}");

    Assert.Empty(function.TypeParameters);
    Assert.Equal("(fn f ((x int)) none (block))", Printer.Print(function));
  }

  // A name given twice is reported, and the repeat dropped, so later stages
  // see each name once (a struct's or enum's crashed the checker).
  [Fact]
  public void ADuplicateName_IsReportedAndDropped()
  {
    var result = Pipeline.Parse("fn f[T, T](x: T) {}");

    Assert.Equal("'T' is a type parameter already", Assert.Single(result.Diagnostics).Message);
    Assert.Equal("(fn f [T] ((x T)) none (block))", Printer.Print(result.Program.Functions[0]));
  }

  [Fact]
  public void AGenericFunction_IsCollectedWithTheOthers()
  {
    const string source = "fn a[T](x: T) {}\nfn b(x: int) {}\n1 >> print";

    var result = Pipeline.Parse(source);

    Assert.Empty(result.Diagnostics);
    Assert.Equal(["a", "b"], result.Program.Functions.Select(f => f.Name));
    Assert.Single(result.Program.Statements);
  }

  // Spans

  [Fact]
  public void EachTypeParameter_SpansItsName()
  {
    const string source = "fn map[T, Item](x: T) {}";

    var function = ParseFunction(source);

    Assert.Equal(["T", "Item"], function.TypeParameters.Select(p => Covered(source, p.Span)));
  }

  [Fact]
  public void TypeParametersOnSeveralLines_SpanTheirNames()
  {
    const string source = "fn f[\n  Key,\n  Value\n](k: Key) {}";

    var function = ParseFunction(source);

    Assert.Equal(["Key", "Value"], function.TypeParameters.Select(p => Covered(source, p.Span)));
    Assert.Equal(3, function.TypeParameters[1].Span.Start.Line);
  }

  // The declaration still spans from fn to the end of its body.
  [Theory]
  [InlineData("fn id[T](x: T): T { x }")]
  [InlineData("fn id[T](x: T): T { x }\n1 >> print")]
  [InlineData("fn f[\n  T\n](x: T) {\n  x\n}")]
  public void TheDeclaration_SpansFromFnToTheBody(string source)
  {
    var function = Assert.Single(Pipeline.Parse(source).Program.Functions);

    Assert.Equal(source[..(source.IndexOf('}') + 1)], Covered(source, function.Span));
  }

  // Errors

  [Fact]
  public void AMissingClosingBracket_IsOneError_AndTheRestStillParses()
  {
    const string source = "fn f[T(x: T) { x }";

    var (tree, diagnostics) = Parse(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal("expected ']'", error.Message);
    Assert.Equal("(", Covered(source, error.Span));
    Assert.Equal("(fn f [T] ((x T)) none (block x))", tree);
  }

  [Theory]
  [InlineData("fn f[1](x: int) {}", "1")]
  [InlineData("fn f[,](x: int) {}", ",")]
  [InlineData("fn f[\"T\"](x: int) {}", "\"T\"")]
  [InlineData("fn f[[T]](x: int) {}", "[")]
  public void SomethingOtherThanAName_IsOneError(string source, string covered)
  {
    var error = ParseError(source);

    Assert.Equal("expected a type parameter name", error.Message);
    Assert.Equal(covered, Covered(source, error.Span));
  }

  [Fact]
  public void AMissingName_PrintsAsMissing()
  {
    var (tree, _) = Parse("fn f[,](x: int) {}");

    Assert.Equal("(fn f [<missing>] ((x int)) none (block))", tree);
  }

  [Fact]
  public void AMissingComma_IsOneErrorAtTheSecondName()
  {
    const string source = "fn f[T U](x: T) {}";

    var error = ParseError(source);

    Assert.Equal("expected ']'", error.Message);
    Assert.Equal("U", Covered(source, error.Span));
  }

  [Fact]
  public void AListWithoutParameters_StillNeedsTheParentheses()
  {
    const string source = "fn f[T] {}";

    var error = ParseError(source);

    Assert.Equal("expected '('", error.Message);
    Assert.Equal("{", Covered(source, error.Span));
  }

  // A broken list affects only its own line.
  [Fact]
  public void ABrokenList_DoesNotSpillIntoTheNextLine()
  {
    const string source = "fn f[1](x: int) {}\n2 >> print";

    var (tree, diagnostics) = Parse(source);

    Assert.Single(diagnostics);
    Assert.EndsWith("(call print 2)", tree);
  }

  [Fact]
  public void AGenericFunctionInABlock_KeepsItsList()
  {
    var parsed = Pipeline.Parse("{ fn f[T](x: T) {} }");

    Assert.Empty(parsed.Diagnostics);
    Assert.Equal("(block (fn f [T] ((x T)) none (block)))", Fors.Syntax.Printer.Print(parsed.Program).Trim());
  }

  // Lambdas don't take a list yet (fn[T](…) is planned for later), so the
  // [ is where a lambda's ( was expected.
  [Fact]
  public void ALambda_DoesNotTakeTypeParametersYet()
  {
    const string source = "fn[T](x: T) { x }";

    var error = ParseError(source);

    Assert.Equal("expected '('", error.Message);
    Assert.Equal("[", Covered(source, error.Span));
  }

  // Running: the compiler ignores the list.

  [Fact]
  public void AGenericFunction_RunsForEveryKindOfValue()
  {
    const string source = """
      fn id[T](x: T): T { x }
      5 >> id >> print
      "a" >> id >> print
      [1, 2] >> id >> print
      """;

    Assert.Equal("5\na\n[1, 2]\n", Run(source));
  }

  [Fact]
  public void AGenericFunctionOverAList_Runs()
  {
    const string source = """
      fn twice[T](items: [T]): [[T]] {
        items >> for item { [item, item] }
      }
      ["a", "b"] >> twice >> print
      [[1], [2]] >> twice >> print
      """;

    Assert.Equal("[[\"a\", \"a\"], [\"b\", \"b\"]]\n[[[1], [1]], [[2], [2]]]\n", Run(source));
  }

  [Fact]
  public void AGenericFunction_RunsFromABuiltFile()
  {
    const string source = "fn first[T](items: [T]): T { items >> get(0) ?? todo(\"empty\") }\n[7, 8] >> first >> print";
    var built = Pipeline.Build(source, "prog.fors");
    Assert.Empty(built.Diagnostics);
    var output = new StringWriter { NewLine = "\n" };

    var result = Pipeline.RunBytecode(built.Bytes!, output);

    Assert.Null(result.FileError);
    Assert.Empty(result.Diagnostics);
    Assert.Equal("7\n", output.ToString());
  }
}
