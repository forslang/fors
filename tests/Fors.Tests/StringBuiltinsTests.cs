using Fors.Runtime;

namespace Fors.Tests;

// lines, split, trim and words, the built-ins that take puzzle input
// apart. Fors strings can't hold a line break or a tab until escape
// sequences exist, so those cases call the native directly with a C#
// string; everything a Fors string can express also runs as a program.
public class StringBuiltinsTests
{
  // These natives never use their context, so it only has to be valid.
  private static readonly NativeContext NoContext =
    new(TextWriter.Null, TextWriter.Null, Span.Empty(new Position(0, 1, 1)));

  private static Value Call(string name, params string[] arguments) =>
    Builtins.Functions.Single(f => f.Name == name)
      .Implementation(NoContext, [.. arguments.Select(Value.String)]);

  private static string[] Strings(Value list) => [.. list.AsList.ToArray().Select(v => v.AsString)];

  private static string CallError(string name, params string[] arguments) =>
    Assert.Throws<RuntimeError>(() => Call(name, arguments)).Message;

  // length and chars count code points without walking the runes one by
  // one; the count must still be EnumerateRunes', lone surrogates included,
  // which no Fors literal can write. The texts are written escaped, since
  // xUnit shows a lone surrogate as U+FFFD and would take two cases for one.
  [Theory]
  [InlineData("")]
  [InlineData("abc")]
  [InlineData("héj")]
  [InlineData("👋")]
  [InlineData("a👋b👋")]
  [InlineData(@"\ud83d")]
  [InlineData(@"\udc4b")]
  [InlineData(@"a\ud83d")]
  [InlineData(@"\udc4b\ud83d")]
  [InlineData(@"\ud83d👋")]
  [InlineData(@"👋\udc4b")]
  public void CodePoints_CountAsEnumerateRunesDoes(string escaped)
  {
    var text = System.Text.RegularExpressions.Regex.Unescape(escaped);
    var expected = text.EnumerateRunes().Count();

    Assert.Equal(expected, Fors.Runtime.Natives.Strings.CodePoints(text));
    Assert.Equal(expected, Call("length", text).AsInt);
    Assert.Equal(expected, Call("chars", text).AsList.Length);
  }

  [Fact]
  public void Chars_GivesEachCharacterAsItsOwnText_SharedOrNot()
  {
    Assert.Equal(["a", "é", "👋", "a", "\u007f", "\0"], Strings(Call("chars", "aé👋a\u007f\0")));
  }

  [Fact]
  public void FromCode_GivesTheCharacter_AsciiOrNot()
  {
    const string source = "use std.strings\n[97, 233, 128075, 0] >> for c { c >> strings.from_code } >> print";

    Assert.Equal("[\"a\", \"é\", \"👋\", \"\0\"]\n", Run(source));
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

  private static Diagnostic RunError(string source) =>
    Assert.Single(RunWithDiagnostics(source).Diagnostics);

  // lines: \n, \r\n and a lone \r all end a line; a final line ending
  // adds no empty item; blank lines in the middle are kept.
  [Theory]
  [InlineData("a\nb", new[] { "a", "b" })]
  [InlineData("a\r\nb", new[] { "a", "b" })]
  [InlineData("a\rb", new[] { "a", "b" })]
  [InlineData("a\nb\r\nc\rd", new[] { "a", "b", "c", "d" })]
  [InlineData("a\nb\n", new[] { "a", "b" })]
  [InlineData("a\r\nb\r\n", new[] { "a", "b" })]
  [InlineData("a\n\nb", new[] { "a", "", "b" })]
  [InlineData("a\r\n\r\nb\r\n", new[] { "a", "", "b" })]
  [InlineData("\n", new[] { "" })]
  [InlineData("\n\n", new[] { "", "" })]
  [InlineData("\na", new[] { "", "a" })]
  [InlineData("abc", new[] { "abc" })]
  [InlineData("", new string[0])]
  public void Lines_SplitsAtEveryLineEnding(string text, string[] expected)
  {
    Assert.Equal(expected, Strings(Call("lines", text)));
  }

  // Lines are not trimmed: spaces and tabs belong to the line.
  [Fact]
  public void Lines_KeepsTheRestOfEachLine()
  {
    Assert.Equal(["  a  ", "\tb", "c d"], Strings(Call("lines", "  a  \n\tb\nc d\n")));
  }

  [Theory]
  [InlineData("\"abc\" >> std.strings.lines >> print", "[\"abc\"]\n")]
  [InlineData("\"\" >> std.strings.lines >> length >> print", "0\n")]
  [InlineData("\"a b\" >> std.strings.lines >> get(0) >> print", "a b\n")]
  public void Lines_RunsInAProgram(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  // split: empty items are kept, at the edges too, so joining the items
  // with the separator always gives the text back.
  [Theory]
  [InlineData("a,b,c", ",", new[] { "a", "b", "c" })]
  [InlineData("a,,b", ",", new[] { "a", "", "b" })]
  [InlineData(",a,", ",", new[] { "", "a", "" })]
  [InlineData(",", ",", new[] { "", "" })]
  [InlineData("abc", ",", new[] { "abc" })]
  [InlineData("", ",", new[] { "" })]
  [InlineData("a, b, c", ", ", new[] { "a", "b", "c" })]
  [InlineData("1 -> 2 -> 3", " -> ", new[] { "1", "2", "3" })]
  [InlineData("aaa", "aa", new[] { "", "a" })]
  [InlineData("ab", "ab", new[] { "", "" })]
  [InlineData("aXbxc", "x", new[] { "aXb", "c" })]
  [InlineData("👋x👋", "x", new[] { "👋", "👋" })]
  [InlineData("a👋b", "👋", new[] { "a", "b" })]
  [InlineData("a\n\nb\nc", "\n\n", new[] { "a", "b\nc" })]
  public void Split_KeepsEmptyItems(string text, string separator, string[] expected)
  {
    var items = Strings(Call("split", text, separator));

    Assert.Equal(expected, items);
    Assert.Equal(text, string.Join(separator, items));
  }

  [Theory]
  [InlineData("\"a,b\" >> std.strings.split(\",\") >> print", "[\"a\", \"b\"]\n")]
  [InlineData("std.strings.split(\"1-2\", \"-\") >> print", "[\"1\", \"2\"]\n")]
  [InlineData("\"1,2,3\" >> std.strings.split(\",\") >> for x { x >> int } >> print", "[1, 2, 3]\n")]
  [InlineData("\"x=1\" >> std.strings.split(\"=\") >> get(1) ?? \"\" >> int >> print", "1\n")]
  public void Split_RunsInAProgram(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  [Fact]
  public void SplitByAnEmptySeparator_SuggestsChars()
  {
    const string source = "\"abc\" >> std.strings.split(\"\")";

    var error = RunError(source);

    Assert.Equal("the separator can't be empty (use 'std.strings.chars' to split into characters)", error.Message);
    Assert.Equal(source, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  // trim removes whitespace at both ends, Unicode whitespace included, and
  // leaves the inside alone.
  [Theory]
  [InlineData("  a  ", "a")]
  [InlineData("\t a \n", "a")]
  [InlineData("\r\na\r\n", "a")]
  [InlineData("a b", "a b")]
  [InlineData("  a  b  ", "a  b")]
  [InlineData("", "")]
  [InlineData("   ", "")]
  [InlineData(" a ", "a")]
  [InlineData("x", "x")]
  public void Trim_RemovesWhitespaceAtBothEnds(string text, string expected)
  {
    Assert.Equal(expected, Call("trim", text).AsString);
  }

  [Theory]
  [InlineData("\"  hi  \" >> std.strings.trim >> print", "hi\n")]
  [InlineData("\"   \" >> std.strings.trim >> length >> print", "0\n")]
  [InlineData("\" 42 \" >> std.strings.trim >> int >> print", "42\n")]
  public void Trim_RunsInAProgram(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  // words splits at runs of any whitespace and drops the empty items, for
  // columns lined up with a varying number of spaces.
  [Theory]
  [InlineData("3   4", new[] { "3", "4" })]
  [InlineData("  a b  ", new[] { "a", "b" })]
  [InlineData("a\tb\nc", new[] { "a", "b", "c" })]
  [InlineData("a \t\r\n b", new[] { "a", "b" })]
  [InlineData("a b c", new[] { "a", "b", "c" })]
  [InlineData("a,b", new[] { "a,b" })]
  [InlineData("x", new[] { "x" })]
  [InlineData("", new string[0])]
  [InlineData("   ", new string[0])]
  [InlineData("\t\n", new string[0])]
  public void Words_SplitsAtRunsOfWhitespace(string text, string[] expected)
  {
    var written = text.Replace("\t", "\\t").Replace("\r", "\\r").Replace("\n", "\\n");
    var printed = expected.Length == 0 ? "[]" : $"[{string.Join(", ", expected.Select(e => $"\"{e}\""))}]";

    Assert.Equal($"{printed}\n", Run($"\"{written}\" >> std.strings.words >> print"));
  }

  [Theory]
  [InlineData("\"3   4\" >> std.strings.words >> print", "[\"3\", \"4\"]\n")]
  [InlineData("\"3   4\" >> std.strings.words >> for n { n >> int } >> print", "[3, 4]\n")]
  [InlineData("\"   \" >> std.strings.words >> length >> print", "0\n")]
  public void Words_RunsInAProgram(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  // With escape sequences, programs can write line breaks and tabs
  // themselves, and split a text into blank-line-separated groups.
  [Theory]
  [InlineData("\"a\\nb\" >> print", "a\nb\n")]
  [InlineData("\"a\\tb\" >> write", "a\tb")]
  [InlineData("\"say \\\"hi\\\"\" >> print", "say \"hi\"\n")]
  [InlineData("\"C:\\\\temp\" >> print", "C:\\temp\n")]
  [InlineData("\"a\\nb\\nc\" >> std.strings.lines >> print", "[\"a\", \"b\", \"c\"]\n")]
  [InlineData("\"a\\r\\nb\" >> std.strings.lines >> print", "[\"a\", \"b\"]\n")]
  [InlineData("\"1\\n2\\n\\n3\" >> std.strings.split(\"\\n\\n\") >> print", "[\"1\\n2\", \"3\"]\n")]
  [InlineData("\"a\\tb  c\" >> std.strings.words >> print", "[\"a\", \"b\", \"c\"]\n")]
  [InlineData("\" \\t x \\n\" >> std.strings.trim >> print", "x\n")]
  [InlineData("\"\\n\" >> length >> print", "1\n")]
  [InlineData("\"\\\\\" >> length >> print", "1\n")]
  [InlineData("[\"x\\ny\", \"\\\"\"] >> print", "[\"x\\ny\", \"\\\"\"]\n")]
  [InlineData("((\"a\\nb\" >> std.strings.lines) == [\"a\", \"b\"]) >> print", "true\n")]
  public void Escapes_RunInAProgram(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  // A printed list of strings is valid Fors: running its text as a list
  // literal prints the same list again.
  [Theory]
  [InlineData("[\"a\\nb\", \"\\t\", \"\\\\\", \"say \\\"hi\\\"\", \"\\r\"]")]
  [InlineData("[[\"\\n\"], [\"x\"]]")]
  public void PrintedList_ReadsBackAsTheSameList(string literal)
  {
    var printed = Run($"{literal} >> print").TrimEnd('\n');

    Assert.Equal(literal, printed);
    Assert.Equal("true\n", Run($"({printed} == {literal}) >> print"));
  }

  [Theory]
  [InlineData("5 >> std.strings.lines", "expected string, found int")]
  [InlineData("none >> std.strings.trim", "expected string, found none")]
  [InlineData("5 >> std.strings.split(\",\")", "expected string, found int")]
  [InlineData("\"a,b\" >> std.strings.split(5)", "expected string, found int")]
  [InlineData("\"a\" >> std.strings.split", "'std.strings.split' takes 2 arguments, got 1")]
  [InlineData("\"a\" >> std.strings.trim(\" \")", "'std.strings.trim' takes 1 argument, got 2")]
  [InlineData("std.strings.lines()", "'std.strings.lines' takes 1 argument, got 0")]
  public void TheWrongArguments_AreARuntimeError(string source, string message)
  {
    Assert.Equal(message, RunError(source).Message);
  }

  [Theory]
  [InlineData("lines")]
  [InlineData("split")]
  [InlineData("trim")]
  public void EachBuiltin_IsAValue(string name)
  {
    Assert.Equal($"<native fn std.strings.{name}>\n", Run($"std.strings.{name} >> print"));
  }

  // The empty separator check doesn't depend on the text.
  [Fact]
  public void SplitOfAnEmptyText_StillNeedsASeparator()
  {
    Assert.Contains("can't be empty", CallError("split", "", ""));
  }

  // These natives have one shape, so the type checker knows what they take
  // and reports anything else at the argument before the program runs.
  [Theory]
  [InlineData("[\"a\"] >> std.strings.words", "expected string, found [string]", "[\"a\"]")]
  public void StringNatives_WithTheWrongArgumentTypes_AreACompileError(string source, string message, string covered)
  {
    var output = new StringWriter { NewLine = "\n" };
    var error = Assert.Single(Pipeline.Run(source, output));

    Assert.Equal(message, error.Message);
    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
    Assert.Equal("", output.ToString());
  }
}
