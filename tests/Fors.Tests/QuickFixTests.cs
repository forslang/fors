namespace Fors.Tests;

// Diagnostic.Fixes: edits attached where a problem is found, which the
// editor offers as quick fixes. Each one is applied to the source here and
// must give a program without that problem.
public class QuickFixTests
{
  private static IReadOnlyList<Diagnostic> Problems(string source)
  {
    var result = Pipeline.Compile(source);
    return [.. result.Diagnostics, .. result.Warnings];
  }

  private static Diagnostic ProblemWith(string source, string message) =>
    Assert.Single(Problems(source), d => d.Message == message);

  private static string Apply(string source, DiagnosticFix fix)
  {
    var text = source;
    foreach (var change in fix.Changes.OrderByDescending(c => c.Span.Start.Index))
    {
      text = text[..change.Span.Start.Index] + change.NewText + text[change.Span.End.Index..];
    }

    return text;
  }

  private static string Fixed(string source, string message, string title)
  {
    var fix = Assert.Single(ProblemWith(source, message).FixList, f => f.Title == title);
    var text = Apply(source, fix);
    Assert.DoesNotContain(Problems(text), d => d.Message == message);
    return text;
  }

  [Fact]
  public void ANameFromAModule_CanBeWrittenInFull()
  {
    Assert.Equal("\"a\" >> std.strings.lines -> ls\nls >> print",
      Fixed("\"a\" >> lines -> ls\nls >> print", "'lines' is not defined", "Write 'std.strings.lines'"));
  }

  [Fact]
  public void ANameFromAModule_CanBeBroughtInWithAUse_BeforeTheFirstLineOfCode()
  {
    Assert.Equal("# Lines.\n\nuse std.strings.lines\n\n\"a\" >> lines -> ls\nls >> print",
      Fixed("# Lines.\n\n\"a\" >> lines -> ls\nls >> print", "'lines' is not defined", "Add 'use std.strings.lines'"));
  }

  [Fact]
  public void ANameFromAModule_CanBeBroughtInWithAUse_BeforeTheOtherUses()
  {
    Assert.Equal("use std.strings.lines\nuse std.lists\n\"a\" >> lines >> lists.sort -> ls\nls >> print",
      Fixed("use std.lists\n\"a\" >> lines >> lists.sort -> ls\nls >> print", "'lines' is not defined",
        "Add 'use std.strings.lines'"));
  }

  [Fact]
  public void ANameInAFunction_GetsTheFixesToo()
  {
    const string source = "fn f(t: string): [string] { t >> lines }\n\"a\" >> f >> print";

    Assert.Equal(["Write 'std.strings.lines'", "Add 'use std.strings.lines'"],
      ProblemWith(source, "'lines' is not defined").FixList.Select(f => f.Title));
  }

  [Fact]
  public void ANameInSeveralModules_GetsAFixForEach()
  {
    Assert.Equal(
      ["Write 'std.lists.max'", "Add 'use std.lists.max'", "Write 'std.math.max'", "Add 'use std.math.max'"],
      ProblemWith("[1] >> max >> print", "'max' is not defined").FixList.Select(f => f.Title));
  }

  [Fact]
  public void ANameNoModuleHas_GetsNoFix()
  {
    Assert.Empty(ProblemWith("nothing_like_it >> print", "'nothing_like_it' is not defined").FixList);
  }

  [Theory]
  [InlineData("0 -> n\nn + 1 => n\nn >> print", "0 -> mut n\nn + 1 => n\nn >> print")]
  [InlineData("fn f() {\n  0 -> n\n  n + 1 => n\n  n >> print\n}\nf()", "fn f() {\n  0 -> mut n\n  n + 1 => n\n  n >> print\n}\nf()")]
  public void ABindAssignedLater_CanBeMadeMutable(string source, string fixedSource)
  {
    Assert.Equal(fixedSource, Fixed(source, "'n' is not mutable", "Make 'n' mutable"));
  }

  [Fact]
  public void AParameterAssigned_GetsNoFix()
  {
    Assert.Empty(ProblemWith("fn f(n: int) { n + 1 => n }\n1 >> f", "'n' is not mutable").FixList);
  }

  [Theory]
  [InlineData("fn f(x: int) { 1 >> print }\n1 >> f", "'x' is never used", "fn f(_x: int) { 1 >> print }\n1 >> f")]
  [InlineData("fn g() {\n  0 -> mut t\n  1 => t\n}\ng()", "'t' is assigned but never read",
    "fn g() {\n  0 -> mut _t\n  1 => _t\n}\ng()")]
  [InlineData("fn helper() { }\n1 >> print", "'helper' is never used", "fn _helper() { }\n1 >> print")]
  public void AnUnusedName_CanBePrefixedWithAnUnderscore(string source, string message, string fixedSource)
  {
    var name = message.Split('\'')[1];

    Assert.Equal(fixedSource, Fixed(source, message, $"Rename to '_{name}'"));
  }

  [Theory]
  [InlineData("if true { 1 } else if false { 2 } else { 3 } -> x\nx >> print",
    "if true { 1 } else false { 2 } else { 3 } -> x\nx >> print")]
  [InlineData("if true { 1 } else if\nfalse { 2 } -> x", "if true { 1 } else \nfalse { 2 } -> x")]
  public void ElseIf_CanLoseItsIf(string source, string fixedSource)
  {
    var fix = Assert.Single(ProblemWith(source, "write 'else x {', not 'else if x {'").FixList);

    Assert.Equal("Remove 'if'", fix.Title);
    Assert.Equal(fixedSource, Apply(source, fix));
  }

  [Fact]
  public void AThrownAwayResult_CanBeDroppedOnPurpose()
  {
    Assert.Equal("fn f(): int {\n  \"1\" >> parse_int -> _\n  2\n}\nf() >> print",
      Fixed("fn f(): int {\n  \"1\" >> parse_int\n  2\n}\nf() >> print", "this Result[int, string] is thrown away",
        "Drop it with '-> _'"));
  }
}
