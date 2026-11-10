using Fors.Lexing;

namespace Fors.Tests;

// String interpolation, "Part {n}: {answer}": each `{…}` in a string holds
// an expression, shown as print would show it. `\{` (and `\}`) write a
// brace; a `}` on its own is just a character. The lexer splits the
// string around its expressions, the parser builds an
// InterpolatedStringExpression, and one Interpolate instruction joins the
// parts.
public class InterpolationTests
{
  private static (IReadOnlyList<Token> Tokens, Diagnostic[] Diagnostics) Lex(string source)
  {
    var diagnostics = new DiagnosticBag();
    var tokens = new Lexer(source, diagnostics).Tokenize().Tokens;
    return (tokens, [.. diagnostics]);
  }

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

  private static string Covered(string source, Span span) => source[span.Start.Index..span.End.Index];

  // Lexing

  [Fact]
  public void AnInterpolatedString_IsSplitAroundItsExpressions()
  {
    const string source = "\"a {x} b {y + 1} c\"";
    var (tokens, diagnostics) = Lex(source);

    Assert.Empty(diagnostics);
    Assert.Equal(
      [
        TokenKind.StringStart, TokenKind.Identifier, TokenKind.StringMiddle, TokenKind.Identifier, TokenKind.Plus,
        TokenKind.Int, TokenKind.StringEnd, TokenKind.EOF,
      ],
      tokens.Select(t => t.Kind));
    Assert.Equal(["a ", " b ", " c"], tokens.Where(t => t.Kind is TokenKind.StringStart or TokenKind.StringMiddle
      or TokenKind.StringEnd).Select(t => (string)t.Value!));
    Assert.Equal(["\"a {", "} b {", "} c\""], tokens.Where(t => t.Kind is TokenKind.StringStart
      or TokenKind.StringMiddle or TokenKind.StringEnd).Select(t => Covered(source, t.Span)));
  }

  [Fact]
  public void AStringWithoutBraces_IsAnOrdinaryString()
  {
    var (tokens, _) = Lex("\"plain } text\"");

    Assert.Equal([TokenKind.String, TokenKind.EOF], tokens.Select(t => t.Kind));
    Assert.Equal("plain } text", tokens[0].Value);
  }

  [Theory]
  [InlineData("\"\\{x}\"", "{x}")]
  [InlineData("\"a \\{ b \\} c\"", "a { b } c")]
  [InlineData("\"}\"", "}")]
  public void EscapedBraces_AreCharacters(string source, string value)
  {
    var (tokens, diagnostics) = Lex(source);

    Assert.Empty(diagnostics);
    Assert.Equal(value, Assert.Single(tokens, t => t.Kind == TokenKind.String).Value);
  }

  // Braces of a block, and strings, inside an interpolation are code.
  [Fact]
  public void BracesAndStringsInsideAnInterpolation_AreCode()
  {
    var (tokens, diagnostics) = Lex("\"{if a { \"x{b}\" } else { \"y\" }}!\"");

    Assert.Empty(diagnostics);
    Assert.Equal(TokenKind.StringEnd, tokens[^2].Kind);
    Assert.Equal("!", tokens[^2].Value);
    Assert.Equal(2, tokens.Count(t => t.Kind == TokenKind.StringStart));
  }

  // An interpolated string ends a statement like a plain one.
  [Fact]
  public void AnInterpolatedString_EndsAStatement()
  {
    Assert.Empty(Pipeline.Parse("\"{1}\"\n\"{2}\"").Diagnostics);
  }

  // Parsing

  [Theory]
  [InlineData("\"a {x} b\"", "(interp \"a \" x \" b\")")]
  [InlineData("\"{x}\"", "(interp x)")]
  [InlineData("\"{x}{y}\"", "(interp x y)")]
  [InlineData("\"n = {xs >> length}\"", "(interp \"n = \" (call length xs))")]
  [InlineData("\"{\"in{x}\"}\"", "(interp (interp \"in\" x))")]
  public void AnInterpolatedString_Parses(string source, string expected)
  {
    var parsed = Pipeline.Parse(source);

    Assert.Empty(parsed.Diagnostics);
    Assert.Equal(expected, Fors.Syntax.Printer.Print(parsed.Program).Trim());
  }

  [Theory]
  [InlineData("\"a {1 + 2\"", "unterminated string")]
  [InlineData("\"a {x\n1", "unterminated string")]
  [InlineData("\"a {x", "unterminated string")]
  [InlineData("\"a {}\"", "expected an expression")]
  [InlineData("\"a {1 2}\"", "expected '}' to end the interpolation")]
  public void ABrokenInterpolation_IsReported(string source, string message)
  {
    Assert.Contains(Pipeline.Parse(source).Diagnostics, d => d.Message == message);
  }

  // Running

  [Theory]
  [InlineData("3 -> part\n\"Part {part}: {55123}\"", "Part 3: 55123")]
  [InlineData("\"{1 + 2}\"", "3")]
  [InlineData("\"{\"text\"}\"", "text")]
  [InlineData("\"{[\"a\", \"b\"]}\"", "[\"a\", \"b\"]")]
  [InlineData("\"{[\"k\": 1]}\"", "[\"k\": 1]")]
  [InlineData("\"{1..4}\"", "1..4")]
  [InlineData("\"{true} {none}\"", "true none")]
  [InlineData("\"{print}\"", "<native fn print>")]
  [InlineData("\"{[1, 2, 3] >> std.lists.sum}\"", "6")]
  [InlineData("\"{if 1 > 2 { \"big\" } else { \"small\" }}\"", "small")]
  [InlineData("\"{\"in{1 + 1}ner\"}\"", "in2ner")]
  [InlineData("\"{fn(x: int) { x * 2 }(21)}\"", "42")]
  [InlineData("\"\\{literal\\}\"", "{literal}")]
  [InlineData("\"👋 {\"日本\"} 👋\"", "👋 日本 👋")]
  public void AnInterpolatedString_ShowsEachValueAsPrintWould(string expression, string expected)
  {
    Assert.Equal($"{expected}\n", Run($"{expression} >> print"));
  }

  [Fact]
  public void AnInterpolatedString_WorksInFunctionsAndLoops()
  {
    const string source = """
      fn report(part: int, answer: int): string { "Part {part}: {answer}" }
      [1, 2] >> for p { report(p, p * 10) } >> print
      """;

    Assert.Equal("[\"Part 1: 10\", \"Part 2: 20\"]\n", Run(source));
  }

  // A program's own `string` doesn't change what interpolation shows.
  [Fact]
  public void AProgramsOwnString_IsNotUsed()
  {
    Assert.Equal("5\n", Run("fn string(x: int): string { \"nope\" }\n\"{5}\" >> print"));
  }

  // A brace in a printed string is escaped, so the output reads back as code.
  [Fact]
  public void APrintedBrace_IsEscaped()
  {
    Assert.Equal("[\"\\{x}\"]\n", Run("[\"\\{x}\"] >> print"));
  }

  [Fact]
  public void AnInterpolatedString_IsAString()
  {
    var error = Assert.Single(Pipeline.Compile("\"{1}\" + 1").Diagnostics);

    Assert.Equal("expected int, found string", error.Message);
  }

  [Fact]
  public void ErrorsInsideAnInterpolation_PointInsideIt()
  {
    const string source = "1 -> n\n\"value: {n + \"a\"} and {x}\" -> s";
    var errors = Pipeline.Compile(source).Diagnostics;

    Assert.Equal(
      [("expected int, found string", "\"a\""), ("'x' is not defined", "x")],
      errors.Select(e => (e.Message, Covered(source, e.Span))));
  }

  [Fact]
  public void AnInterpolatedString_CompilesToOneInstruction()
  {
    var disassembly = Pipeline.Compile("1 -> x\n\"a {x} b\" -> s").Disassembly;

    Assert.Contains("Interpolate     parts 3", disassembly);
  }

  [Fact]
  public void AnInterpolatedString_RunsFromABuiltFile()
  {
    var built = Pipeline.Build("2 -> n\n\"n = {n}\" >> print", "prog.fors");
    Assert.Empty(built.Diagnostics);
    var output = new StringWriter { NewLine = "\n" };

    Assert.Empty(Pipeline.RunBytecode(built.Bytes, output).Diagnostics);
    Assert.Equal("n = 2\n", output.ToString());
  }

  // The editor sees the names inside an interpolation.
  [Fact]
  public void HoverSeesANameInsideAnInterpolation()
  {
    var symbols = Pipeline.Analyze("5 -> count\n\"{count}\" >> print").Symbols;

    Assert.Equal(2, symbols.Count(s => s.Name == "count"));
  }
}
