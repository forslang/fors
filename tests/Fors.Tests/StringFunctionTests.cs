namespace Fors.Tests;

// The std.strings functions added with the library plan: join, replace,
// upper, lower, trim_start, trim_end, index_of, count, ints, is_digit,
// is_letter, is_space, code and from_code as natives, and repeat, reverse,
// split_once, pad_left and pad_right written in Fors on top of them.
public class StringFunctionTests
{
  private static (string Output, IReadOnlyList<Diagnostic> Diagnostics) RunWithDiagnostics(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output);
    return (output.ToString(), diagnostics);
  }

  private static string Value(string expression)
  {
    var (output, diagnostics) = RunWithDiagnostics($"use std.strings\n{expression} >> print");
    Assert.Empty(diagnostics);
    return output.TrimEnd('\n');
  }

  private static (string Message, string Covered) Error(string expression)
  {
    var source = $"use std.strings\n{expression}";
    var error = Assert.Single(RunWithDiagnostics(source).Diagnostics);
    return (error.Message, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  [Theory]
  [InlineData("[\"a\", \"b\", \"c\"] >> strings.join(\", \")", "a, b, c")]
  [InlineData("[\"a\"] >> strings.join(\", \")", "a")]
  [InlineData("[] >> strings.join(\",\")", "")]
  [InlineData("\"a-b-c\" >> strings.replace(\"-\", \"+\")", "a+b+c")]
  [InlineData("\"aaa\" >> strings.replace(\"aa\", \"b\")", "ba")]
  [InlineData("\"abc\" >> strings.replace(\"x\", \"y\")", "abc")]
  [InlineData("\"Hello, Åsa!\" >> strings.upper", "HELLO, ÅSA!")]
  [InlineData("\"Hello, Åsa!\" >> strings.lower", "hello, åsa!")]
  [InlineData("\"i\" >> strings.upper", "I")]
  [InlineData("\"[{\"  hi  \" >> strings.trim_start}]\"", "[hi  ]")]
  [InlineData("\"[{\"  hi  \" >> strings.trim_end}]\"", "[  hi]")]
  [InlineData("\"hello\" >> strings.index_of(\"l\")", "2")]
  [InlineData("\"h👋llo\" >> strings.index_of(\"llo\")", "2")]
  [InlineData("\"abc\" >> strings.index_of(\"x\")", "none")]
  [InlineData("\"abc\" >> strings.index_of(\"\")", "0")]
  [InlineData("\"aaaa\" >> strings.count(\"aa\")", "2")]
  [InlineData("\"a,b,,c\" >> strings.count(\",\")", "3")]
  [InlineData("\"abc\" >> strings.count(\"x\")", "0")]
  [InlineData("\"move 3 from -1 to 12\" >> strings.ints", "[3, -1, 12]")]
  [InlineData("\"x=-5, y=007\" >> strings.ints", "[-5, 7]")]
  [InlineData("\"3-4\" >> strings.ints", "[3, -4]")]
  [InlineData("\"no numbers - here\" >> strings.ints", "[]")]
  [InlineData("\"-9223372036854775808\" >> strings.ints", "[-9223372036854775808]")]
  [InlineData("\"123\" >> strings.is_digit", "true")]
  [InlineData("\"12a\" >> strings.is_digit", "false")]
  [InlineData("\"\" >> strings.is_digit", "false")]
  [InlineData("\"٣\" >> strings.is_digit", "false")]
  [InlineData("\"åäö\" >> strings.is_letter", "true")]
  [InlineData("\"a1\" >> strings.is_letter", "false")]
  [InlineData("\"\" >> strings.is_letter", "false")]
  [InlineData("\" \\t\" >> strings.is_space", "true")]
  [InlineData("\" a\" >> strings.is_space", "false")]
  [InlineData("\"a\" >> strings.code", "97")]
  [InlineData("\"👋\" >> strings.code", "128075")]
  [InlineData("97 >> strings.from_code", "a")]
  [InlineData("128075 >> strings.from_code", "👋")]
  [InlineData("\"ab\" >> strings.repeat(3)", "ababab")]
  [InlineData("\"ab\" >> strings.repeat(0)", "")]
  [InlineData("\"ab👋\" >> strings.reverse", "👋ba")]
  [InlineData("\"\" >> strings.reverse", "")]
  [InlineData("\"key=value=x\" >> strings.split_once(\"=\")", "(\"key\", \"value=x\")")]
  [InlineData("\"a -> b\" >> strings.split_once(\" -> \")", "(\"a\", \"b\")")]
  [InlineData("\"=x\" >> strings.split_once(\"=\")", "(\"\", \"x\")")]
  [InlineData("\"key\" >> strings.split_once(\"=\")", "none")]
  [InlineData("\"7\" >> strings.pad_left(3, \"0\")", "007")]
  [InlineData("\"abcd\" >> strings.pad_left(2, \"0\")", "abcd")]
  [InlineData("\"ab\" >> strings.pad_right(4, \".\")", "ab..")]
  [InlineData("\"👋\" >> strings.pad_right(2, \".\")", "👋.")]
  public void TheFunctions_GiveTheirResults(string expression, string expected)
  {
    Assert.Equal(expected, Value(expression));
  }

  // from_code gives back what code took apart, for every kind of character.
  [Theory]
  [InlineData("a")]
  [InlineData("Å")]
  [InlineData("日")]
  [InlineData("👋")]
  public void FromCode_UndoesCode(string character)
  {
    Assert.Equal(character, Value($"\"{character}\" >> strings.code >> strings.from_code"));
  }

  [Theory]
  [InlineData("\"abc\" >> strings.replace(\"\", \"x\")", "the text to replace can't be empty")]
  [InlineData("\"abc\" >> strings.count(\"\")", "the text to count can't be empty")]
  [InlineData("\"99999999999999999999\" >> strings.ints", "99999999999999999999 is too large for an int")]
  [InlineData("\"ab\" >> strings.code", "expected one character, found \"ab\"")]
  [InlineData("\"\" >> strings.code", "expected one character, found \"\"")]
  [InlineData("-1 >> strings.from_code", "-1 is not a character's code")]
  [InlineData("55296 >> strings.from_code", "55296 is not a character's code")]
  [InlineData("1114112 >> strings.from_code", "1114112 is not a character's code")]
  [InlineData("\"ab\" >> strings.repeat(-1)", "can't repeat something -1 times")]
  [InlineData("\"ab\" >> strings.split_once(\"\")", "the separator can't be empty")]
  [InlineData("\"7\" >> strings.pad_left(3, \"00\")", "the fill must be one character, not \"00\"")]
  [InlineData("\"7\" >> strings.pad_right(3, \"\")", "the fill must be one character, not \"\"")]
  public void Mistakes_AreRuntimeErrorsAtTheCall(string expression, string message)
  {
    Assert.Equal((message, expression), Error(expression));
  }

  [Theory]
  [InlineData("[1, 2] >> strings.join(\",\")", "expected [string], found [int]")]
  [InlineData("\"a\" >> strings.pad_left(\"3\", \"0\")", "expected int, found string")]
  [InlineData("5 >> strings.upper", "expected string, found int")]
  public void WrongArguments_AreCompileErrors(string expression, string message)
  {
    Assert.Equal(message, Error(expression).Message);
  }

  // strings.reverse and lists.reverse are different functions of the same
  // name, each in its module.
  [Fact]
  public void SameNamesInTwoModules_AreTwoFunctions()
  {
    Assert.Equal(
      "cba\n[3, 2, 1]",
      Value("\"abc\" >> std.strings.reverse >> print\n[1, 2, 3] >> std.lists.reverse"));
  }
}
