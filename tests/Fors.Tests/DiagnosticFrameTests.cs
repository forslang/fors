using Fors.Cli;

namespace Fors.Tests;

// The CLI's error frames: the message, the location, the source lines a
// diagnostic is about with ^ under its span and - under related places,
// and its notes. And the structure the compiler and the type checker give
// their diagnostics, which the frames draw: hints, related places, notes.
public class DiagnosticFrameTests
{
  private static Diagnostic CompileError(string source) =>
    Assert.Single(Pipeline.Compile(source).Diagnostics);

  private static string Frame(string source) =>
    DiagnosticRenderer.Render(CompileError(source), "prog.fors", source, color: false);

  // Frames

  [Fact]
  public void AnError_IsDrawnAroundItsSourceWithItsHint()
  {
    const string source = "\"a\" >> lines";

    Assert.Equal("""
      error: 'lines' is not defined
        ┌─ prog.fors:1:8
        │
      1 │ "a" >> lines
        │        ^^^^^ did you mean 'std.strings.lines'?

      """, Frame(source));
  }

  [Fact]
  public void ARelatedPlace_IsDrawnOnItsOwnLine()
  {
    const string source = "fn small(n: int): bool { n < limit }\n5 >> small >> print\n10 -> limit";

    Assert.Equal("""
      error: 'small' uses 'limit' before it is bound
        ┌─ prog.fors:2:6
        │
      2 │ 5 >> small >> print
        │      ^^^^^
      3 │ 10 -> limit
        │       ----- 'limit' is bound here

      """, Frame(source));
  }

  // Lines in between are left out, marked with a dot; the gutter is as
  // wide as the largest line number.
  [Fact]
  public void LinesInBetween_AreLeftOut()
  {
    const string source = "fn double(n: int): int { n * 2 }\n\n\n\n\n\n\n\n\ndouble(1, 2)";

    Assert.Equal("""
      error: 'double' takes 1 argument, got 2
         ┌─ prog.fors:10:1
         │
       1 │ fn double(n: int): int { n * 2 }
         │    ------ 'double' is declared here
         ·
      10 │ double(1, 2)
         │ ^^^^^^^^^^^^

      """, Frame(source));
  }

  [Fact]
  public void Notes_FollowTheFrame()
  {
    const string source = "0 -> count\ncount + 1 => count";

    Assert.Equal("""
      error: 'count' is not mutable
        ┌─ prog.fors:2:1
        │
      1 │ 0 -> count
        │      ----- 'count' is bound here
      2 │ count + 1 => count
        │ ^^^^^^^^^^^^^^^^^^
        = note: bind it with '-> mut count' to change it

      """, Frame(source));
  }

  // On one line, the primary mark comes first, then the others by column.
  [Fact]
  public void SeveralMarksOnOneLine_GetARowEach()
  {
    const string source = "[\"a\": 1, \"a\": 2] -> m";

    Assert.Equal("""
      error: duplicate key "a" in map literal
        ┌─ prog.fors:1:10
        │
      1 │ ["a": 1, "a": 2] -> m
        │          ^^^
        │  --- first used here

      """, Frame(source));
  }

  // Columns are terminal cells: wide characters take two, a tab four.
  [Theory]
  [InlineData("fn f(s: string): int { 1 }\nf(\"日本\", 1)", "  │ ^^^^^^^^^^^^")]
  [InlineData("fn f(s: string): int { 1 }\nf(\"👋\", 1)", "  │ ^^^^^^^^^^")]
  public void WideCharacters_TakeTwoCells(string source, string marks)
  {
    Assert.Contains(marks + "\n", Frame(source));
  }

  [Fact]
  public void Tabs_AreExpandedAndCounted()
  {
    var frame = Frame("{\n\t\"日本\" -> s\n\ts + 1\n}");

    Assert.Contains("3 │     s + 1\n", frame);
    Assert.Contains("  │     ^\n", frame);
  }

  [Theory]
  [InlineData("abc", 3)]
  [InlineData("日本", 4)]
  [InlineData("👋", 2)]
  [InlineData("é", 1)]
  [InlineData("\t", 4)]
  [InlineData("", 0)]
  [InlineData("🚀🚀", 4)]
  [InlineData("☕", 2)]
  [InlineData("✅", 2)]
  [InlineData("★", 1)]
  public void Width_CountsTerminalCells(string text, int width)
  {
    Assert.Equal(width, DiagnosticRenderer.Width(text));
  }

  // A span over several lines is marked to the end of its first.
  [Fact]
  public void ASpanOverSeveralLines_IsMarkedToTheEndOfItsFirstLine()
  {
    var frame = Frame("1 + [\n  2]");

    Assert.Contains("1 │ 1 + [\n  │     ^\n", frame);
  }

  // A runtime error has no labels, but gets the frame.
  [Fact]
  public void ARuntimeError_GetsAFrameToo()
  {
    const string source = "\"ok\" >> print\n1 / 0";
    var error = Assert.Single(Pipeline.Run(source, TextWriter.Null));

    Assert.Equal("""
      error: division by zero
        ┌─ prog.fors:2:1
        │
      2 │ 1 / 0
        │ ^^^^^

      """, DiagnosticRenderer.Render(error, "prog.fors", source, color: false));
  }

  // Without the source (a built file whose source is gone), the places are
  // listed as text.
  [Fact]
  public void WithoutTheSource_ThePlacesAreListed()
  {
    var error = CompileError("0 -> count\ncount + 1 => count");

    Assert.Equal("""
      error: 'count' is not mutable
        ┌─ prog.fors:2:1
        · prog.fors:1:6: 'count' is bound here
        = note: bind it with '-> mut count' to change it

      """, DiagnosticRenderer.Render(error, "prog.fors", null, color: false));
  }

  [Fact]
  public void TheShortForm_IsOneLineWithTheHint()
  {
    Assert.Equal("prog.fors:1:8: error: 'lines' is not defined (did you mean 'std.strings.lines'?)\n",
      DiagnosticRenderer.RenderShort(CompileError("\"a\" >> lines"), "prog.fors"));
  }

  [Fact]
  public void Colour_IsOnlyUsedWhenAsked()
  {
    var error = CompileError("\"a\" >> lines");

    Assert.Contains("\e[31m", DiagnosticRenderer.Render(error, "prog.fors", "\"a\" >> lines", color: true));
    Assert.DoesNotContain("\e[", DiagnosticRenderer.Render(error, "prog.fors", "\"a\" >> lines", color: false));
  }

  // The structure the stages give their diagnostics

  [Theory]
  [InlineData("fn f(): int { 1 }\nfn f(): int { 2 }", "'f' is already defined", 1, "first defined here")]
  [InlineData("fn f(): int { 1 }\n1 -> f", "'f' is already defined", 1, "first defined here")]
  [InlineData("use std.strings.split\nfn split(): int { 1 }", "'split' is already defined", 1, "first defined here")]
  [InlineData("1 -> x\n2 => x", "'x' is not mutable", 1, "'x' is bound here")]
  [InlineData("{ 1 -> x\n2 => x }", "'x' is not mutable", 1, "'x' is bound here")]
  [InlineData("fn f(n: int) {\n  1 => n\n}", "'n' is not mutable", 1, "'n' is a parameter here")]
  [InlineData("[1] >> for x {\n  2 => x\n}", "'x' is not mutable", 1, "'x' is bound by 'for' here")]
  [InlineData("fn f(): int { 1 }\n2 => f", "'f' is not mutable", 1, "'f' is declared here")]
  [InlineData("[\"a\": 1,\n\"a\": 2]", "duplicate key \"a\" in map literal", 1, "first used here")]
  [InlineData("if true { \"a\" }\nelse { 1 }", "'if' and 'else' have different types: string and int", 1, "this is string")]
  [InlineData("0 -> mut n\n\"a\" => n", "expected int, found string", 1, "'n' is int from here")]
  [InlineData("fn f(n: int): int { n }\nf(\"a\")", "expected int, found string", 1, "'n' is declared here")]
  [InlineData("fn f(n: int): int { n }\nf()", "'f' takes 1 argument, got 0", 1, "'f' is declared here")]
  public void AnError_PointsAtTheOtherPlaceItIsAbout(string source, string message, int line, string text)
  {
    var errors = Pipeline.Compile(source).Diagnostics;
    var error = Assert.Single(errors, e => e.Message == message);
    var related = Assert.Single(error.RelatedLabels);

    Assert.Equal((line, text), (related.Span.Start.Line, related.Text));
  }

  [Fact]
  public void NotMutable_SaysHowToBindItOnlyForABind()
  {
    Assert.Equal(["bind it with '-> mut x' to change it"], CompileError("1 -> x\n2 => x").NoteLines);
    Assert.Empty(CompileError("fn f(n: int) {\n  1 => n\n}").NoteLines);
  }

  [Fact]
  public void AMutableCaptured_PointsAtItsBindAndExplains()
  {
    var error = CompileError("{ 0 -> mut n\n  fn(): int { n } }");

    Assert.Equal("a lambda can't use the mutable 'n'", error.Message);
    Assert.Equal("'n' is bound here", Assert.Single(error.RelatedLabels).Text);
    Assert.Equal(["a lambda copies the values it uses when it is created, so it wouldn't see 'n' change"],
      error.NoteLines);
  }

  [Theory]
  [InlineData("\"a\" >> lines", "'lines' is not defined", "did you mean 'std.strings.lines'?")]
  [InlineData("max(1, 2)", "'max' is not defined", "did you mean 'std.lists.max', 'std.math.max' or 'std.sets.max'?")]
  [InlineData("fn(x) { x } -> f", "can't infer the type of 'x'", "write it as 'x: type'")]
  [InlineData("nope", "'nope' is not defined", null)]
  public void AHint_IsKeptApartFromTheMessage(string source, string message, string? hint)
  {
    var error = CompileError(source);

    Assert.Equal((message, hint), (error.Message, error.Hint));
    Assert.Equal(hint is null ? message : $"{message} ({hint})", error.MessageWithHint);
  }

  // The command line

  [Theory]
  [InlineData("run")]
  [InlineData("build")]
  public void ErrorFormat_TakesFrameOrShort(string command)
  {
    Assert.Empty(new Fors.Cli.Commands.ForsCommand().Parse([command, "a.fors", "--error-format", "short"]).Errors);
    Assert.Empty(new Fors.Cli.Commands.ForsCommand().Parse([command, "a.fors", "--error-format", "frame"]).Errors);
    Assert.NotEmpty(new Fors.Cli.Commands.ForsCommand().Parse([command, "a.fors", "--error-format", "fancy"]).Errors);
  }
}
