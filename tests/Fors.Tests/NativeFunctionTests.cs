using Fors.Lexing;
using Fors.Syntax;

namespace Fors.Tests;

// native fn declares a function written in C# without a body, for the
// standard library's declaration files, which give the natives their
// signatures and documentation. The parser accepts it at the top level of
// any file; the compiler refuses it, since the standard library's files are
// only ever parsed, never compiled.
public class NativeFunctionTests
{
  private static (string Tree, IReadOnlyList<Diagnostic> Diagnostics) Parse(string source)
  {
    var result = Pipeline.Parse(source);
    return (Printer.Print(result.Program), result.Diagnostics);
  }

  private static NativeFunctionDeclaration ParseNative(string source)
  {
    var result = Pipeline.Parse(source);
    Assert.Empty(result.Diagnostics);
    return Assert.Single(result.Program.NativeFunctions);
  }

  private static Diagnostic ParseError(string source) => Assert.Single(Pipeline.Parse(source).Diagnostics);

  private static string Covered(string source, Span span) => source[span.Start.Index..span.End.Index];

  // The keyword

  [Fact]
  public void Native_IsAKeyword()
  {
    var token = Pipeline.Parse("native").Tokens[0];

    Assert.Equal(TokenKind.Native, token.Kind);
  }

  [Theory]
  [InlineData("natives")]
  [InlineData("native_fn")]
  [InlineData("is_native")]
  public void ANameContainingNative_IsStillAName(string name)
  {
    Assert.Equal(TokenKind.Identifier, Pipeline.Parse(name).Tokens[0].Kind);
  }

  [Fact]
  public void Native_CantBeBound()
  {
    Assert.NotEmpty(Pipeline.Parse("1 -> native").Diagnostics);
  }

  // The tree

  [Theory]
  [InlineData(
    "native fn split(text: string, separator: string): [string]",
    "(native fn split ((text string) (separator string)) [string])")]
  [InlineData("native fn print(value: T)", "(native fn print ((value T)) none)")]
  [InlineData("native fn now(): int", "(native fn now () int)")]
  [InlineData("native fn f()", "(native fn f () none)")]
  [InlineData("native fn get[T](items: [T], index: int): T", "(native fn get [T] ((items [T]) (index int)) T)")]
  [InlineData(
    "native fn keys[K, V](entries: [K: V]): [K]",
    "(native fn keys [K V] ((entries [K: V])) [K])")]
  [InlineData(
    "native fn apply(run: fn(int): int, value: int): int",
    "(native fn apply ((run fn(int): int) (value int)) int)")]
  public void NativeFunctions_PrintWithoutABody(string source, string expected)
  {
    var (tree, diagnostics) = Parse(source);

    Assert.Empty(diagnostics);
    Assert.Equal(expected, tree);
  }

  [Fact]
  public void ANativeFunction_KeepsItsParts()
  {
    var native = ParseNative("native fn get[T](items: [T], index: int): T");

    Assert.Equal("get", native.Name);
    Assert.Equal(["T"], native.TypeParameters.Select(p => p.Name));
    Assert.Equal(["items", "index"], native.Parameters.Select(p => p.Name));
    Assert.Equal("T", Printer.Print(native.ReturnType!));
  }

  [Fact]
  public void WithoutAReturnType_TheReturnTypeIsNull()
  {
    Assert.Null(ParseNative("native fn print(value: T)").ReturnType);
  }

  // Natives go into a list of their own, never among the functions.
  [Fact]
  public void NativesFunctionsAndStatements_GoIntoTheirOwnLists()
  {
    const string source = "fn a() {}\nnative fn b()\nnative fn c(): int\nx";

    var result = Pipeline.Parse(source);

    Assert.Empty(result.Diagnostics);
    Assert.Equal(["a"], result.Program.Functions.Select(f => f.Name));
    Assert.Equal(["b", "c"], result.Program.NativeFunctions.Select(f => f.Name));
    Assert.Single(result.Program.Statements);
  }

  [Fact]
  public void AProgram_PrintsNativesAfterFunctions()
  {
    const string source = "native fn b()\nx\nfn a() {}\nuse std.strings";

    Assert.Equal(
      "(use std.strings)\n(fn a () none (block))\n(native fn b () none)\nx",
      Parse(source).Tree);
  }

  // Newlines inside ( don't count, so a long signature may span lines.
  [Theory]
  [InlineData("native fn f(\n  a: int,\n  b: int,\n): int")]
  [InlineData("native fn f(\n  a: int,\n  b: int\n): int")]
  [InlineData("native fn f(\r\n  a: int, # the first\r\n  b: int\r\n): int")]
  public void TheParameters_CanSpanSeveralLines(string source)
  {
    var (tree, diagnostics) = Parse(source);

    Assert.Empty(diagnostics);
    Assert.Equal("(native fn f ((a int) (b int)) int)", tree);
  }

  // A declaration ends at its line: the next line is a statement of its own.
  [Fact]
  public void ADeclaration_EndsAtItsLine()
  {
    var (tree, diagnostics) = Parse("native fn f(): int\n1 >> print");

    Assert.Empty(diagnostics);
    Assert.Equal("(native fn f () int)\n(call print 1)", tree);
  }

  // Doc comments are ordinary comments directly above a declaration; they
  // stay in the comment list and leave the declaration alone.
  [Fact]
  public void DocComments_StayInTheCommentList()
  {
    const string source = "# Splits the text.\n# Keeps empty items.\nnative fn split(text: string): [string]";

    var result = Pipeline.Parse(source);

    Assert.Empty(result.Diagnostics);
    Assert.Equal(["# Splits the text.", "# Keeps empty items."], result.Comments.Select(c => c.Text));
    Assert.Single(result.Program.NativeFunctions);
  }

  // Spans

  [Theory]
  [InlineData("native fn split(text: string): [string]")]
  [InlineData("native fn print(value: T)")]
  [InlineData("native fn f()")]
  [InlineData("native fn get[T](items: [T]): T")]
  [InlineData("native fn f(\n  a: int\n): int")]
  public void TheSpan_RunsFromNativeToTheEndOfTheSignature(string source)
  {
    Assert.Equal(source, Covered(source, ParseNative(source).Span));
  }

  [Fact]
  public void TheSpan_EndsBeforeACommentOnTheSameLine()
  {
    const string source = "native fn f(): int  # the answer\nx";

    Assert.Equal("native fn f(): int", Covered(source, ParseNative(source).Span));
  }

  [Fact]
  public void TheParts_SpanWhatTheyCover()
  {
    const string source = "native fn get[T](items: [T], index: int): T";

    var native = ParseNative(source);

    Assert.Equal(["T"], native.TypeParameters.Select(p => Covered(source, p.Span)));
    Assert.Equal(["items: [T]", "index: int"], native.Parameters.Select(p => Covered(source, p.Span)));
    Assert.Equal("T", Covered(source, native.ReturnType!.Span));
  }

  // Errors

  [Theory]
  [InlineData("native split(x: int)", "expected 'fn' after 'native'", "split")]
  [InlineData("native 5", "expected 'fn' after 'native'", "5")]
  [InlineData("native fn (x: int)", "expected a function name", "(")]
  [InlineData("native fn 5(x: int)", "expected a function name", "5")]
  [InlineData("native fn f: int", "expected '('", ":")]
  [InlineData("native fn f(x int)", "expected ':' after parameter name", "int")]
  [InlineData("native fn f(x: int", "expected ')'", "")]
  [InlineData("native fn f(): ", "expected a type", "")]
  public void ABrokenDeclaration_IsOneError(string source, string message, string covered)
  {
    var error = ParseError(source);

    Assert.Equal(message, error.Message);
    Assert.Equal(covered, Covered(source, error.Span));
  }

  [Fact]
  public void NativeAlone_IsOneError()
  {
    var (tree, diagnostics) = Parse("native");

    Assert.Equal("expected 'fn' after 'native'", Assert.Single(diagnostics).Message);
    Assert.Equal("(native fn <missing> () none)", tree);
  }

  [Fact]
  public void AMissingName_PrintsAsMissing()
  {
    Assert.Equal("(native fn <missing> ((x int)) none)", Parse("native fn (x: int)").Tree);
  }

  // A body isn't part of a native declaration, so the { is left over.
  [Fact]
  public void ABody_IsLeftOverAsOneError()
  {
    const string source = "native fn f() { 1 }";

    var (tree, diagnostics) = Parse(source);

    var error = Assert.Single(diagnostics);
    Assert.Equal("expected end of line", error.Message);
    Assert.Equal("{", Covered(source, error.Span));
    Assert.Equal("(native fn f () none)", tree);
  }

  // A broken declaration affects only its own line.
  [Theory]
  [InlineData("native split(x: int)\n2 >> print")]
  [InlineData("native fn f() { 1 }\n2 >> print")]
  [InlineData("native fn f(x int)\n2 >> print")]
  public void ABrokenDeclaration_DoesNotSpillIntoTheNextLine(string source)
  {
    var (tree, diagnostics) = Parse(source);

    Assert.Single(diagnostics);
    Assert.EndsWith("(call print 2)", tree);
  }

  [Theory]
  [InlineData("{ native fn f() }")]
  [InlineData("if true { native fn f(): int }")]
  [InlineData("fn g() { native fn f() }")]
  public void ANativeInABlock_IsReportedAndDropped(string source)
  {
    var result = Pipeline.Parse(source);

    var error = Assert.Single(result.Diagnostics);
    Assert.Equal("native functions can only be declared at the top level", error.Message);
    Assert.Equal("native", Covered(source, error.Span));
    Assert.Empty(result.Program.NativeFunctions);
  }

  // Compiling: natives only belong in the standard library's files, so in
  // a program they are an error.

  [Fact]
  public void ANativeInAProgram_IsACompileError()
  {
    var output = new StringWriter { NewLine = "\n" };

    var diagnostics = Pipeline.Run("native fn print(value: int)\n1 >> print", output);

    Assert.Equal("native functions can only be declared in the standard library", Assert.Single(diagnostics).Message);
    Assert.Equal("", output.ToString());
  }

  [Fact]
  public void EveryNativeInAProgram_IsReported()
  {
    var diagnostics = Pipeline.Compile("native fn a()\nnative fn b(): int").Diagnostics;

    Assert.Equal(2, diagnostics.Count);
    Assert.All(
      diagnostics,
      d => Assert.Equal("native functions can only be declared in the standard library", d.Message));
  }

  // Checking a standard library file (SourceKind.StandardLibrary), as the
  // language server does when one is opened: natives are allowed, and only
  // their signatures are checked.

  public static TheoryData<string> StdFiles() =>
    new(Directory.EnumerateFiles(Pipeline.StandardLibraryFolder, "*.fors").Select(Path.GetFileName).Order()!);

  [Theory]
  [MemberData(nameof(StdFiles))]
  public void EveryStdFile_ChecksCleanlyAsTheStandardLibrary(string file)
  {
    var source = File.ReadAllText(Path.Combine(Pipeline.StandardLibraryFolder, file));

    Assert.Empty(Pipeline.Compile(source, SourceKind.StandardLibrary).Diagnostics);
  }

  [Fact]
  public void NativesWithSeveralShapes_AreFineInTheStandardLibrary()
  {
    const string source = "native fn size(text: string): int\nnative fn size[T](items: [T]): int";

    Assert.Empty(Pipeline.Compile(source, SourceKind.StandardLibrary).Diagnostics);
  }

  [Fact]
  public void AnUnknownTypeInANativeSignature_IsReportedInTheStandardLibrary()
  {
    const string source = "native fn f[T](a: strng, b: T): [nmbr]";

    var diagnostics = Pipeline.Compile(source, SourceKind.StandardLibrary).Diagnostics;

    Assert.Equal(["unknown type 'strng'", "unknown type 'nmbr'"], diagnostics.Select(d => d.Message));
    Assert.Equal(["strng", "nmbr"], diagnostics.Select(d => Covered(source, d.Span)));
  }

  [Fact]
  public void AParseErrorInAStdFile_IsReported()
  {
    var diagnostics = Pipeline.Compile("native fn f(a: int", SourceKind.StandardLibrary).Diagnostics;

    Assert.Equal("expected ')'", Assert.Single(diagnostics).Message);
  }

  [Fact]
  public void AnUnknownTypeInANativeInAProgram_IsReportedToo()
  {
    var messages = Pipeline.Compile("native fn f(a: strng)").Diagnostics.Select(d => d.Message);

    Assert.Equal(["native functions can only be declared in the standard library", "unknown type 'strng'"],
      messages.Order(StringComparer.Ordinal));
  }

  [Fact]
  public void TheStdFolder_IsWhereTheDeclarationsAreLoadedFrom()
  {
    Assert.All(Pipeline.Modules.Where(m => m.File is not null),
      m => Assert.True(Pipeline.IsStandardLibraryFile(m.File!), m.File));
    Assert.All(Pipeline.Builtins.SelectMany(b => b.Declarations),
      d => Assert.True(Pipeline.IsStandardLibraryFile(d.File), d.File));
  }

  [Fact]
  public void AFileInTheStdFolder_BelongsToTheStandardLibrary()
  {
    var folder = Pipeline.StandardLibraryFolder;

    Assert.True(Pipeline.IsStandardLibraryFile(Path.Combine(folder, "prelude.fors")));
    Assert.True(Pipeline.IsStandardLibraryFile(Path.Combine(folder, "not_there_yet.fors")));
    Assert.True(Pipeline.IsStandardLibraryFile(Path.Combine(folder, "http", "requests.fors")));
    Assert.True(Pipeline.IsStandardLibraryFile(Path.Combine(folder, "..", "Std", "math.fors")));
  }

  [Fact]
  public void AFileOutsideTheStdFolder_IsAProgram()
  {
    var folder = Pipeline.StandardLibraryFolder;

    Assert.False(Pipeline.IsStandardLibraryFile(Path.Combine(folder + "Extra", "prelude.fors")));
    Assert.False(Pipeline.IsStandardLibraryFile(Path.Combine(folder, "..", "prelude.fors")));
    Assert.False(Pipeline.IsStandardLibraryFile(Path.Combine(folder, "notes.txt")));
    Assert.False(Pipeline.IsStandardLibraryFile(folder));
    Assert.False(Pipeline.IsStandardLibraryFile(Path.Combine(Path.GetTempPath(), "Std", "prelude.fors")));
    Assert.False(Pipeline.IsStandardLibraryFile(""));
  }
}
