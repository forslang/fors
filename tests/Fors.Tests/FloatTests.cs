using Fors.Lexing;

namespace Fors.Tests;

// Floats, 64-bit IEEE doubles: literals, printing, arithmetic that never
// stops the program (1.0 / 0.0 is inf, 0.0 / 0.0 nan), a total order in
// which nan equals itself and comes last, no mixing with ints without a
// conversion, and std.floats.
public class FloatTests
{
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

  private static string Value(string expression) => Run($"use std.floats\n({expression}) >> print").TrimEnd('\n');

  private static (string Message, string Covered) Error(string source)
  {
    var error = Assert.Single(RunWithDiagnostics(source).Diagnostics);
    return (error.Message, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  private static IReadOnlyList<Token> Tokens(string source) =>
    Pipeline.Parse(source).Tokens.Where(t => t.Kind is not (TokenKind.EOF or TokenKind.Terminator)).ToList();

  [Theory]
  [InlineData("1.5", 1.5)]
  [InlineData("0.25", 0.25)]
  [InlineData("1e9", 1e9)]
  [InlineData("1E9", 1e9)]
  [InlineData("2.5e-3", 2.5e-3)]
  [InlineData("1e+3", 1e3)]
  [InlineData("007.50", 7.5)]
  public void AFloatLiteral_IsOneToken(string source, double value)
  {
    var token = Assert.Single(Tokens(source));

    Assert.Equal(TokenKind.Float, token.Kind);
    Assert.Equal(value, (double)token.Value!);
    Assert.Equal(source, token.Text);
  }

  // A point needs a digit after it, an exponent digits too, and right after
  // a dot a number is a tuple's item.
  [Theory]
  [InlineData("1..5", new[] { "Int", "DotDot", "Int" })]
  [InlineData("1..=5", new[] { "Int", "DotDotEqual", "Int" })]
  [InlineData("1.x", new[] { "Int", "Dot", "Identifier" })]
  [InlineData("p.0.1", new[] { "Identifier", "Dot", "Int", "Dot", "Int" })]
  [InlineData("p.0e1", new[] { "Identifier", "Dot", "Int", "Identifier" })]
  [InlineData("1e", new[] { "Int", "Identifier" })]
  [InlineData("1ex", new[] { "Int", "Identifier" })]
  [InlineData("1.5.2", new[] { "Float", "Dot", "Int" })]
  public void NotEveryDotOrE_MakesAFloat(string source, string[] kinds)
  {
    Assert.Equal(kinds.Select(Enum.Parse<TokenKind>), Tokens(source).Select(t => t.Kind));
  }

  [Fact]
  public void ALiteralTooLarge_IsAnError()
  {
    var diagnostic = Assert.Single(Pipeline.Parse("1e999").Diagnostics);

    Assert.Equal("number too large for a float", diagnostic.Message);
  }

  [Theory]
  [InlineData("1.5", "1.5")]
  [InlineData("3.0", "3.0")]
  [InlineData("-2.5", "-2.5")]
  [InlineData("-0.0", "-0.0")]
  [InlineData("0.1 + 0.2", "0.30000000000000004")]
  [InlineData("1e21", "1e21")]
  [InlineData("1.5e-7", "1.5e-7")]
  [InlineData("123456789.0", "123456789.0")]
  [InlineData("1.0 / 0.0", "inf")]
  [InlineData("-1.0 / 0.0", "-inf")]
  [InlineData("0.0 / 0.0", "nan")]
  [InlineData("[1.0, 2.5]", "[1.0, 2.5]")]
  [InlineData("(1.0, \"a\")", "(1.0, \"a\")")]
  [InlineData("\"{1.5} and {2.0 * 3.0}\"", "1.5 and 6.0")]
  [InlineData("2.0 >> string", "2.0")]
  public void Floats_PrintAsTheyReadBack(string expression, string expected)
  {
    Assert.Equal(expected, Value(expression));
  }

  // What a float prints as reads back as the same float.
  [Theory]
  [InlineData("0.1")]
  [InlineData("1e21")]
  [InlineData("1.7976931348623157e308")]
  [InlineData("5e-324")]
  [InlineData("123.456")]
  public void APrintedFloat_ReadsBackTheSame(string literal)
  {
    var printed = Value(literal);

    Assert.Equal("true", Value($"{printed} == {literal}"));
    Assert.Equal(printed, Value(printed));
  }

  [Theory]
  [InlineData("1.5 + 2.25", "3.75")]
  [InlineData("1.5 - 2.0", "-0.5")]
  [InlineData("1.5 * 2.0", "3.0")]
  [InlineData("7.0 / 2.0", "3.5")]
  [InlineData("7.5 % 2.0", "1.5")]
  [InlineData("-7.5 % 2.0", "-1.5")]
  [InlineData("-(2.5)", "-2.5")]
  [InlineData("1e308 * 10.0", "inf")]
  [InlineData("(1.0 / 0.0) - (1.0 / 0.0)", "nan")]
  [InlineData("1.0 % 0.0", "nan")]
  public void Arithmetic_FollowsIeee(string expression, string expected)
  {
    Assert.Equal(expected, Value(expression));
  }

  // nan equals itself and orders after everything; -0.0 equals 0.0.
  [Theory]
  [InlineData("0.0 / 0.0 == 0.0 / 0.0", "true")]
  [InlineData("0.0 / 0.0 != 0.0 / 0.0", "false")]
  [InlineData("-0.0 == 0.0", "true")]
  [InlineData("0.0 / 0.0 > 1.0 / 0.0", "true")]
  [InlineData("1.0 < 0.0 / 0.0", "true")]
  [InlineData("0.0 / 0.0 <= 0.0 / 0.0", "true")]
  [InlineData("-1.0 / 0.0 < -1e308", "true")]
  [InlineData("1.5 < 2.5", "true")]
  [InlineData("2.5 >= 2.5", "true")]
  [InlineData("[0.0 / 0.0] == [0.0 / 0.0]", "true")]
  public void Floats_HaveATotalOrder(string expression, string expected)
  {
    Assert.Equal(expected, Value(expression));
  }

  [Fact]
  public void Floats_SortAndWorkAsMapKeys()
  {
    Assert.Equal("[-inf, -1.0, 2.5, inf, nan]", Value("[2.5, 0.0 / 0.0, -1.0, 1.0 / 0.0, -1.0 / 0.0] >> std.lists.sort"));
    Assert.Equal("-1.0", Value("[2.5, -1.0, 0.0 / 0.0] >> std.lists.min ?? 0.0"));
    Assert.Equal("nan", Value("[2.5, -1.0, 0.0 / 0.0] >> std.lists.max ?? 0.0"));
    Assert.Equal("[-0.0: \"b\", nan: \"c\"]", Value("[0.0: \"a\"] >> set(-0.0, \"b\") >> set(0.0 / 0.0, \"c\")"));
    Assert.Equal("c", Value("[0.0 / 0.0: \"c\"] >> get(0.0 / 0.0) ?? \"\""));
  }

  // -0.0 equals 0.0, so as keys of one literal they are the same key; a
  // negative key is checked when the map is made, at the whole literal.
  [Fact]
  public void MinusZeroAndZero_AreOneKey()
  {
    Assert.Equal(
      ("duplicate key 0.0 in map literal", "[0.0: \"a\", -0.0: \"b\"]"),
      Error("[0.0: \"a\", -0.0: \"b\"] >> print"));
  }

  [Fact]
  public void SortBy_TakesFloatKeys()
  {
    Assert.Equal("[\"b\", \"a\"]", Value("[\"a\", \"b\"] >> std.lists.sort_by(fn(s) { if s == \"a\" { 2.5 } else { 0.5 } })"));
  }

  [Theory]
  [InlineData("1 + 1.5", "expected int, found float", "1.5")]
  [InlineData("1.5 + 1", "expected float, found int", "1")]
  [InlineData("1.5 < 2", "expected float, found int", "2")]
  [InlineData("1.5 == 1", "expected float, found int", "1")]
  [InlineData("\"a\" + 1.5", "expected float, found string", "\"a\"")]
  [InlineData("1.5 -> x: int", "expected int, found float", "1.5")]
  [InlineData("1.5..3", "expected int, found float", "1.5")]
  [InlineData("[1.5] >> get(0.0)", "expected int, found float", "0.0")]
  public void FloatsAndInts_DontMix(string source, string message, string covered)
  {
    Assert.Equal((message, covered), Error(source));
  }

  [Fact]
  public void Mixing_HintsAtTheConversions()
  {
    var error = Assert.Single(RunWithDiagnostics("1 + 1.5").Diagnostics);

    Assert.Equal("turn the int into a float with float(…), or the float into an int with int(…)", error.Hint);
  }

  // Values the checker can't type still meet the VM's own checks.
  [Theory]
  [InlineData("1", "1.5", "expected int, found float")]
  [InlineData("1.5", "1", "expected float, found int")]
  public void MixingUntypedValues_IsARuntimeError(string left, string right, string message)
  {
    var source = $"fn(a: unknown, b: unknown) {{ a + b }}({left}, {right}) >> print";

    Assert.Equal(message, Error(source).Message);
  }

  [Theory]
  [InlineData("3 >> float", "3.0")]
  [InlineData("-3 >> float", "-3.0")]
  [InlineData("2.5 >> float", "2.5")]
  [InlineData("\"2.5\" >> float", "2.5")]
  [InlineData("\"-1e3\" >> float", "-1000.0")]
  [InlineData("\"+4\" >> float", "4.0")]
  [InlineData("\"inf\" >> float", "inf")]
  [InlineData("\"-inf\" >> float", "-inf")]
  [InlineData("\"nan\" >> float", "nan")]
  [InlineData("2.7 >> int", "2")]
  [InlineData("-2.7 >> int", "-2")]
  [InlineData("-0.5 >> int", "0")]
  [InlineData("\"2.5\" >> parse_float", "Ok(2.5)")]
  [InlineData("\"x\" >> parse_float", "Err(\"can't convert \\\"x\\\" to float\")")]
  [InlineData("9007199254740993 >> float >> int", "9007199254740992")]
  public void Conversions_GiveTheirValues(string expression, string expected)
  {
    Assert.Equal(expected, Value(expression));
  }

  [Theory]
  [InlineData("\"1.\"")]
  [InlineData("\".5\"")]
  [InlineData("\" 1.5\"")]
  [InlineData("\"1,5\"")]
  [InlineData("\"1e\"")]
  [InlineData("\"Infinity\"")]
  [InlineData("\"1e999\"")]
  [InlineData("\"\"")]
  public void Parsing_IsStrict(string text)
  {
    Assert.Equal(
      $"can't convert {text} to float",
      Error($"{text} >> float >> print").Message);
  }

  [Theory]
  [InlineData("(1.0 / 0.0) >> int", "can't convert inf to int")]
  [InlineData("(0.0 / 0.0) >> int", "can't convert nan to int")]
  [InlineData("1e19 >> int", "can't convert 1e19 to int")]
  public void AFloatAnIntCantHold_IsAnErrorWhenConverted(string expression, string message)
  {
    Assert.Equal(message, Error($"{expression} >> print").Message);
  }

  [Fact]
  public void AFloatConstant_SurvivesABuiltFile()
  {
    var built = Pipeline.Build("[2.5, -0.0, 1e21] >> print", "prog.fors");
    Assert.Empty(built.Diagnostics);

    var output = new StringWriter { NewLine = "\n" };
    var result = Pipeline.RunBytecode(built.Bytes, output);

    Assert.Empty(result.Diagnostics);
    Assert.Equal("[2.5, -0.0, 1e21]\n", output.ToString());
  }

  [Fact]
  public void AStructField_CanBeAFloatWithAFloatDefault()
  {
    Assert.Equal(
      "Point(x: 1.5, y: -0.5)\n",
      Run("struct Point { x: float, y: float = -0.5 }\nPoint(x: 1.5) >> print"));
  }

  [Theory]
  [InlineData("2.0 >> floats.sqrt", "1.4142135623730951")]
  [InlineData("-1.0 >> floats.sqrt", "nan")]
  [InlineData("0.0 >> floats.ln", "-inf")]
  [InlineData("100.0 >> floats.log10", "2.0")]
  [InlineData("8.0 >> floats.log2", "3.0")]
  [InlineData("0.0 >> floats.exp", "1.0")]
  [InlineData("0.0 >> floats.sin", "0.0")]
  [InlineData("0.0 >> floats.cos", "1.0")]
  [InlineData("floats.atan2(1.0, 0.0) * 2.0 == floats.pi()", "true")]
  [InlineData("floats.pi()", "3.141592653589793")]
  [InlineData("floats.e()", "2.718281828459045")]
  [InlineData("2.0 >> floats.pow(10.0)", "1024.0")]
  [InlineData("2.7 >> floats.floor", "2")]
  [InlineData("-2.7 >> floats.floor", "-3")]
  [InlineData("2.1 >> floats.ceil", "3")]
  [InlineData("-2.7 >> floats.ceil", "-2")]
  [InlineData("2.5 >> floats.round", "3")]
  [InlineData("-2.5 >> floats.round", "-3")]
  [InlineData("2.4 >> floats.round", "2")]
  [InlineData("(0.0 / 0.0) >> floats.is_nan", "true")]
  [InlineData("1.0 >> floats.is_nan", "false")]
  [InlineData("(1.0 / 0.0) >> floats.is_finite", "false")]
  [InlineData("1.0 >> floats.is_finite", "true")]
  [InlineData("3.14159 >> floats.format(2)", "3.14")]
  [InlineData("2.0 >> floats.format(0)", "2")]
  [InlineData("2.5 >> floats.format(3)", "2.500")]
  [InlineData("(1.0 / 0.0) >> floats.format(2)", "inf")]
  [InlineData("-3.5 >> std.math.abs", "3.5")]
  [InlineData("-0.0 >> std.math.abs", "0.0")]
  [InlineData("1.5 >> std.math.min(0.5)", "0.5")]
  [InlineData("1.5 >> std.math.max(0.5)", "1.5")]
  [InlineData("1.5 >> std.math.clamp(0.0, 1.0)", "1.0")]
  [InlineData("[1.5, 2.5] >> std.lists.sum", "4.0")]
  [InlineData("[1.5] >> slice(0..0) >> std.lists.sum", "0.0")]
  public void TheFloatsModule_GivesItsResults(string expression, string expected)
  {
    Assert.Equal(expected, Value(expression));
  }

  [Theory]
  [InlineData("0.1 + 0.2", "0.3", true)]
  [InlineData("1.0", "1.0", true)]
  [InlineData("1.0", "1.0000000001", true)]
  [InlineData("1.0", "1.0000001", false)]
  [InlineData("1e20", "1e20 + 1e5", true)]
  [InlineData("1e20", "1.0000001e20", false)]
  [InlineData("0.1 + 0.2 - 0.3", "0.0", true)]
  [InlineData("0.0", "1e-6", false)]
  [InlineData("-0.0", "0.0", true)]
  [InlineData("-1.0", "1.0", false)]
  [InlineData("1.0 / 0.0", "1.0 / 0.0", true)]
  [InlineData("1.0 / 0.0", "1e308", false)]
  [InlineData("1.0 / 0.0", "-1.0 / 0.0", false)]
  [InlineData("0.0 / 0.0", "0.0 / 0.0", true)]
  [InlineData("0.0 / 0.0", "1.0", false)]
  public void Close_IgnoresRoundingOnly(string a, string b, bool expected)
  {
    Assert.Equal(expected ? "true" : "false", Value($"floats.close({a}, {b})"));
    Assert.Equal(expected ? "true" : "false", Value($"floats.close({b}, {a})"));
  }

  [Theory]
  [InlineData("(1.0 / 0.0) >> floats.round", "can't convert inf to int")]
  [InlineData("1e300 >> floats.floor", "can't convert 1e300 to int")]
  [InlineData("1.5 >> floats.format(-1)", "can't show -1 decimals (0 to 100)")]
  [InlineData("1.5 >> std.math.clamp(2.0, 1.0)", "low (2.0) is greater than high (1.0)")]
  public void TheFloatsModule_ReportsWhatItCantDo(string expression, string message)
  {
    Assert.Equal(message, Error($"use std.floats\n{expression} >> print").Message);
  }

  [Theory]
  [InlineData("1.5")]
  [InlineData("-1.5")]
  public void AFloat_IsNoPattern(string pattern)
  {
    var source = $"1.5 -> x\nx >> match {{ {pattern} {{ 1 }} }} >> print";

    Assert.Equal(("a float can't be a pattern; compare it with '==' or '<' in an if instead", pattern), Error(source));
  }

  [Fact]
  public void AFloat_IsMatchedWithAWildcard()
  {
    Assert.Equal("a\n", Run("1.5 -> x\nx >> match { _ { \"a\" } } >> print"));
  }

  [Fact]
  public void TheFormatter_KeepsFloatsAndTheirMinus()
  {
    var result = Pipeline.Format("1.5e-3  -  -2.5 -> x\n");

    Assert.Equal("1.5e-3 - -2.5 -> x\n", result.Text);
  }
}
