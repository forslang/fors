using Fors.Runtime;

namespace Fors.Tests;

// The built-in functions, run end to end through Pipeline.Run like the
// programs in VirtualMachineTests: print and length, how the program can
// replace or shadow them, and the native call itself.
public class BuiltinsTests
{
  private static (string Output, IReadOnlyList<Diagnostic> Diagnostics) RunWithDiagnostics(
    string source, string newLine = "\n")
  {
    var output = new StringWriter { NewLine = newLine };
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

  private static string Covered(string source, Span span) => source[span.Start.Index..span.End.Index];

  // Two modules may have a member of the same name (std.lists.max and
  // std.math.max), but each full path is one built-in.
  [Fact]
  public void Builtins_HaveDistinctFullPaths()
  {
    var paths = Builtins.Functions.Select(f => f.FullPath).ToList();

    Assert.Equal(paths.Count, paths.Distinct().Count());
  }

  // The prelude holds the basic operations on collections plus print,
  // write, int and string; everything else lives in a module under std.
  [Theory]
  [InlineData("print", null)]
  [InlineData("write", null)]
  [InlineData("length", null)]
  [InlineData("string", null)]
  [InlineData("int", null)]
  [InlineData("get", null)]
  [InlineData("get_or", null)]
  [InlineData("has", null)]
  [InlineData("set", null)]
  [InlineData("push", null)]
  [InlineData("remove", null)]
  [InlineData("chars", "std.strings")]
  [InlineData("lines", "std.strings")]
  [InlineData("words", "std.strings")]
  [InlineData("split", "std.strings")]
  [InlineData("trim", "std.strings")]
  [InlineData("keys", "std.maps")]
  [InlineData("values", "std.maps")]
  [InlineData("entries", "std.maps")]
  [InlineData("read_file", "std.io")]
  public void Builtin_IsInItsModule(string name, string? module)
  {
    var native = Assert.Single(Builtins.Functions, f => f.Name == name);

    Assert.Equal(module, native.Module);
    Assert.Equal(module is null ? name : $"{module}.{name}", native.FullPath);
  }

  [Fact]
  public void EveryModule_IsUnderStd()
  {
    Assert.All(
      Builtins.Functions.Where(f => f.Module is not null),
      f => Assert.StartsWith("std.", f.Module));
  }

  // Bytecode files record each built-in by its full path, so a function
  // moving between modules also refuses files built before.
  [Fact]
  public void BuiltFile_RecordsTheFullPaths()
  {
    var bytes = Pipeline.Build("1 >> print", "test.fors").Bytes;
    var text = System.Text.Encoding.UTF8.GetString(bytes);

    Assert.Contains("std.strings.lines", text);
    Assert.Contains("std.io.read_file", text);
  }

  [Theory]
  [InlineData("print")]
  [InlineData("length")]
  [InlineData("write")]
  [InlineData("string")]
  [InlineData("int")]
  [InlineData("chars")]
  [InlineData("get")]
  [InlineData("read_file")]
  [InlineData("lines")]
  [InlineData("split")]
  [InlineData("trim")]
  [InlineData("words")]
  [InlineData("push")]
  [InlineData("has")]
  [InlineData("set")]
  [InlineData("remove")]
  [InlineData("keys")]
  [InlineData("values")]
  [InlineData("entries")]
  public void Builtin_IsInTheList(string name)
  {
    Assert.Contains(Builtins.Functions, f => f.Name == name);
  }

  [Theory]
  [InlineData("5 >> print", "5")]
  [InlineData("\"hi\" >> print", "hi")]
  [InlineData("true >> print", "true")]
  [InlineData("none >> print", "none")]
  [InlineData("[\"a\", \"b\"] >> print", "[\"a\", \"b\"]")]
  [InlineData("(1..3) >> print", "1..3")]
  [InlineData("print(7)", "7")]
  public void Print_WritesTheValueAndANewline(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  // print always ends a line with "\n", whatever the writer's NewLine is, so
  // output is the same on every system.
  [Fact]
  public void Print_WritesALineFeedWhateverTheWritersNewLine()
  {
    var (output, diagnostics) = RunWithDiagnostics("1 >> print\n2 >> print", newLine: "\r\n");

    Assert.Empty(diagnostics);
    Assert.Equal("1\n2\n", output);
  }

  [Fact]
  public void Print_ReturnsNone()
  {
    Assert.Equal("x\ntrue\n", Run("(\"x\" >> print == none) >> print"));
  }

  [Theory]
  [InlineData("print()", "'print' takes 1 argument, got 0", "print()")]
  [InlineData("print(1, 2)", "'print' takes 1 argument, got 2", "print(1, 2)")]
  public void PrintWithTheWrongNumberOfArguments_IsARuntimeErrorAtTheCall(string source, string message, string call)
  {
    var error = RunError(source);

    Assert.Equal(message, error.Message);
    Assert.Equal(call, Covered(source, error.Span));
  }

  // A built-in is an ordinary function value: it can be printed, compared,
  // bound to a variable, passed to a function and called from it.
  [Theory]
  [InlineData("print >> print", "<native fn print>")]
  [InlineData("[print, write] >> print", "[<native fn print>, <native fn write>]")]
  [InlineData("(print == print) >> print", "true")]
  [InlineData("(print == write) >> print", "false")]
  [InlineData("print -> p\n(p == print) >> print", "true")]
  [InlineData("print -> p\n\"via a variable\" >> p", "via a variable")]
  [InlineData("fn apply(s: string, f: fn(string)) { s >> f }\n\"passed along\" >> apply(print)", "passed along")]
  public void Builtin_IsAFunctionValue(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  [Fact]
  public void Builtin_IsCalledFromInsideAFunction()
  {
    Assert.Equal("inside\n", Run("fn f() { \"inside\" >> print }\nf()"));
  }

  // The native call removes the callee and its arguments and leaves its
  // result where the callee was, so the values around the call survive.
  [Theory]
  [InlineData("[1, [5, 6] >> length, 3] >> print", "[1, 2, 3]")]
  [InlineData("(10 + ([1, 2] >> length)) >> print", "12")]
  [InlineData("{\n  7 -> a\n  a + ([0] >> length)\n} >> print", "8")]
  public void NativeCall_KeepsTheValuesAroundIt(string source, string expected)
  {
    Assert.Equal(expected + "\n", Run(source));
  }

  [Fact]
  public void ManyNativeCalls_DoNotGrowTheStack()
  {
    Assert.Equal("100000\n", Run("0 -> mut sum\n0..100000 >> for i { sum + ([i] >> length) => sum }\nsum >> print"));
  }

  // A program's own function with a built-in's name replaces the built-in
  // for the whole program, also on the lines above it.
  [Fact]
  public void FunctionWithABuiltinsName_ReplacesTheBuiltin()
  {
    Assert.Equal(
      "99\n99\n",
      Run("([1, 2, 3] >> length) >> print\nfn length(xs: [int]): int { 99 }\n([] >> length) >> print"));
  }

  // It replaces the built-in inside its own body too, so a function named
  // print that prints calls itself until the stack is full.
  [Fact]
  public void FunctionNamedPrintThatPrints_CallsItself()
  {
    Assert.Equal("stack overflow", RunError("fn print(s: string) { s >> print }\n\"hi\" >> print").Message);
  }

  [Fact]
  public void TwoFunctionsWithABuiltinsName_AreStillReported()
  {
    var (_, diagnostics) = RunWithDiagnostics("fn print(s: string) {}\nfn print(s: string) {}");

    Assert.Equal("'print' is already defined", Assert.Single(diagnostics).Message);
  }

  // A variable may take a built-in's name, so adding a built-in never breaks
  // a program; from its bind on, the name means the variable.
  [Fact]
  public void VariableWithABuiltinsName_ShadowsIt()
  {
    Assert.Equal("3\n", Run("[1, 2, 3] >> length -> n\n0 -> length\nn + length >> print"));
  }

  [Fact]
  public void CallingAShadowedBuiltin_CallsTheVariable()
  {
    Assert.Equal("expected function, found int", RunError("1 -> print\n\"hi\" >> print").Message);
  }

  [Fact]
  public void BuiltinUsedAboveAVariableOfItsName_IsStillTheBuiltin()
  {
    Assert.Equal("first\n", Run("\"first\" >> print\n1 -> print"));
  }

  // The use-before-bind check follows the globals a body touches; a
  // built-in has no body and no binding, and must not trip it.
  [Theory]
  [InlineData("fn f() { \"x\" >> print }\nf()\n1 -> y", "x\n")]
  [InlineData("fn f(): int { [1] >> length }\nf() >> print\n1 -> y", "1\n")]
  public void FunctionsUsingBuiltins_PassTheUseBeforeBindCheck(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  [Theory]
  [InlineData("[1, 2, 3] >> length", "3")]
  [InlineData("[] >> length", "0")]
  [InlineData("[[1, 2]] >> length", "1")]
  [InlineData("(2..5) >> length", "3")]
  [InlineData("(1..=3) >> length", "3")]
  [InlineData("(5..1) >> length", "0")]
  [InlineData("(0..0) >> length", "0")]
  [InlineData("\"abc\" >> length", "3")]
  [InlineData("\"\" >> length", "0")]
  public void Length_CountsTheItems(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Run($"({expression}) >> print"));
  }

  // A string's length is its number of code points, the same unit chars
  // will use, not the number of UTF-16 units C# stores.
  [Theory]
  [InlineData("héllo", 5)]
  [InlineData("\U0001F44B", 1)]
  [InlineData("a\U0001F44Bb", 3)]
  [InlineData("åäö", 3)]
  public void LengthOfAString_CountsCodePoints(string text, int expected)
  {
    Assert.Equal($"{expected}\n", Run($"(\"{text}\" >> length) >> print"));
  }

  [Fact]
  public void Length_WorksInAComparison()
  {
    Assert.Equal("empty\n", Run("\"\" -> out\nif out >> length == 0 { \"empty\" >> print }"));
  }

  [Fact]
  public void LengthOfAHugeRange_IsAnOverflow()
  {
    Assert.Equal("integer overflow", RunError("(-2000000000..2000000000) >> length").Message);
  }

  [Theory]
  [InlineData("length()", "'length' takes 1 argument, got 0")]
  [InlineData("length([1], [2])", "'length' takes 1 argument, got 2")]
  public void LengthWithTheWrongNumberOfArguments_IsARuntimeError(string source, string message)
  {
    Assert.Equal(message, RunError(source).Message);
  }

  // An error inside a native points at the call, also inside a function.
  [Fact]
  public void ErrorInANativeCalledFromAFunction_PointsAtTheCallInTheFunction()
  {
    // g is a variable the checker can't type, so the error is found when
    // the native runs.
    const string source = "none -> mut g\n5 => g\nfn f(): int { g >> length }\nf()";
    var error = RunError(source);

    Assert.Equal("g >> length", Covered(source, error.Span));
  }

  // write prints like print, without the newline.
  [Theory]
  [InlineData("\"a\" >> write\n\"b\" >> write", "ab")]
  [InlineData("\"Name: \" >> write\n\"Sebastian\" >> print", "Name: Sebastian\n")]
  [InlineData("1 >> write\n2 >> write\n\"\" >> print", "12\n")]
  [InlineData("[\"a\", \"b\"] >> write", "[\"a\", \"b\"]")]
  [InlineData("\"\" >> write", "")]
  public void Write_PrintsWithoutANewline(string source, string expected)
  {
    Assert.Equal(expected, Run(source));
  }

  [Fact]
  public void Write_ReturnsNone()
  {
    Assert.Equal("xtrue\n", Run("(write(\"x\") == none) >> print"));
  }

  [Theory]
  [InlineData("write()", "'write' takes 1 argument, got 0")]
  [InlineData("write(1, 2)", "'write' takes 1 argument, got 2")]
  public void WriteWithTheWrongNumberOfArguments_IsARuntimeError(string source, string message)
  {
    Assert.Equal(message, RunError(source).Message);
  }

  [Fact]
  public void OutputBeforeAnError_IsKept()
  {
    var (output, diagnostics) = RunWithDiagnostics("\"partial \" >> write\n1 / 0");

    Assert.Equal("partial ", output);
    Assert.Equal("division by zero", Assert.Single(diagnostics).Message);
  }

  // string turns a value into exactly the text print would show for it.
  [Theory]
  [InlineData("5", "5")]
  [InlineData("-3", "-3")]
  [InlineData("0", "0")]
  [InlineData("true", "true")]
  [InlineData("false", "false")]
  [InlineData("none", "none")]
  [InlineData("\"hi\"", "hi")]
  [InlineData("\"\"", "")]
  [InlineData("[\"a\", \"b\"]", "[\"a\", \"b\"]")]
  [InlineData("[]", "[]")]
  [InlineData("(1..=3)", "1..4")]
  [InlineData("print", "<native fn print>")]
  public void String_GivesTheTextPrintWouldShow(string value, string expected)
  {
    // write prints a string as it is, so the output is the string itself.
    Assert.Equal(expected, Run($"{value} >> string >> write"));
  }

  [Fact]
  public void String_GivesAString()
  {
    Assert.Equal("true\ntrue\n", Run("(5 >> string == \"5\") >> print\n(5 >> string >> string == \"5\") >> print"));
  }

  [Fact]
  public void StringOfAFunction_ShowsItsName()
  {
    Assert.Equal("<fn f>\n", Run("fn f() {}\nf >> string >> print"));
  }

  // ++ doesn't convert, so a number has to go through string first.
  [Fact]
  public void String_MakesANumberJoinable()
  {
    Assert.Equal("n = 5\n", Run("\"n = \" ++ (5 >> string) >> print"));
    Assert.Equal("expected string, found int", RunError("\"n = \" ++ 5").Message);
  }

  [Fact]
  public void LengthOfAString_CountsTheDigits()
  {
    Assert.Equal("5\n", Run("(12345 >> string >> length) >> print"));
  }

  [Theory]
  [InlineData("string()", "'string' takes 1 argument, got 0")]
  [InlineData("string(1, 2)", "'string' takes 1 argument, got 2")]
  public void StringWithTheWrongNumberOfArguments_IsARuntimeError(string source, string message)
  {
    Assert.Equal(message, RunError(source).Message);
  }

  // The type name and the function don't clash: a type stands only in an
  // annotation, a function only in an expression.
  [Fact]
  public void StringAsATypeAndAsAFunction_DoNotClash()
  {
    Assert.Equal("7!\n", Run("fn shout(s: string): string { s ++ \"!\" }\n7 >> string >> shout >> print"));
  }

  // int parses a string of ASCII digits with an optional sign.
  [Theory]
  [InlineData("\"42\"", "42")]
  [InlineData("\"0\"", "0")]
  [InlineData("\"-7\"", "-7")]
  [InlineData("\"+5\"", "5")]
  [InlineData("\"007\"", "7")]
  [InlineData("\"2147483647\"", "2147483647")]
  [InlineData("\"-2147483648\"", "-2147483648")]
  public void Int_ParsesAString(string text, string expected)
  {
    Assert.Equal(expected + "\n", Run($"({text} >> int) >> print"));
  }

  [Fact]
  public void Int_GivesAnInt()
  {
    Assert.Equal("43\ntrue\n", Run("(\"42\" >> int) + 1 >> print\n(\"42\" >> int == 42) >> print"));
  }

  [Theory]
  [InlineData("5")]
  [InlineData("-5")]
  [InlineData("0")]
  public void IntOfAnInt_IsTheSameInt(string number)
  {
    Assert.Equal(number + "\n", Run($"({number} >> int) >> print"));
  }

  // string and int undo each other for every int.
  [Theory]
  [InlineData(0)]
  [InlineData(123)]
  [InlineData(-45)]
  [InlineData(int.MaxValue)]
  public void IntOfStringOfANumber_IsTheNumber(int number)
  {
    var literal = number < 0 ? $"(0 - {-number})" : $"{number}";

    Assert.Equal($"{number}\n", Run($"({literal} >> string >> int) >> print"));
  }

  // The parse is strict: anything but an optional sign and ASCII digits,
  // such as spaces, separators or other digits, can't be converted. The
  // text is quoted in the message, so an empty one or spaces show.
  [Theory]
  [InlineData("abc")]
  [InlineData("")]
  [InlineData(" 42")]
  [InlineData("42 ")]
  [InlineData("1_000")]
  [InlineData("1,000")]
  [InlineData("4.2")]
  [InlineData("-")]
  [InlineData("--1")]
  [InlineData("0x10")]
  [InlineData("４２")]
  public void IntOfANonNumber_IsARuntimeError(string text)
  {
    Assert.Equal($"can't convert \"{text}\" to int", RunError($"\"{text}\" >> int").Message);
  }

  [Theory]
  [InlineData("2147483648")]
  [InlineData("-2147483649")]
  [InlineData("99999999999")]
  public void IntOfANumberTooBigForAnInt_IsARuntimeError(string text)
  {
    Assert.Equal($"can't convert \"{text}\" to int", RunError($"\"{text}\" >> int").Message);
  }

  // The minus sign is always ASCII, whatever the machine's culture (Swedish
  // formatting writes U+2212).
  [Fact]
  public void Int_DoesNotDependOnTheCulture()
  {
    var original = System.Globalization.CultureInfo.CurrentCulture;
    try
    {
      System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("sv-SE");

      Assert.Equal("-5\n", Run("(\"-5\" >> int) >> print"));
      Assert.Equal("can't convert \"−5\" to int", RunError("\"−5\" >> int").Message);
    }
    finally
    {
      System.Globalization.CultureInfo.CurrentCulture = original;
    }
  }

  [Theory]
  [InlineData("int()", "'int' takes 1 argument, got 0")]
  [InlineData("int(\"1\", \"2\")", "'int' takes 1 argument, got 2")]
  public void IntWithTheWrongNumberOfArguments_IsARuntimeError(string source, string message)
  {
    Assert.Equal(message, RunError(source).Message);
  }

  [Fact]
  public void IntAsATypeAndAsAFunction_DoNotClash()
  {
    Assert.Equal("43\n", Run("fn next(n: int): int { n + 1 }\n\"42\" >> int >> next >> print"));
  }

  // chars splits a string into a list of one-character strings.
  [Theory]
  [InlineData("Hello", "[\"H\", \"e\", \"l\", \"l\", \"o\"]")]
  [InlineData("a", "[\"a\"]")]
  [InlineData("", "[]")]
  [InlineData("a b", "[\"a\", \" \", \"b\"]")]
  [InlineData("12", "[\"1\", \"2\"]")]
  public void Chars_SplitsAStringIntoCharacters(string text, string expected)
  {
    Assert.Equal(expected + "\n", Run($"(\"{text}\" >> std.strings.chars) >> print"));
  }

  // A character is one code point, so an emoji (two UTF-16 units in C#)
  // stays whole.
  [Theory]
  [InlineData("\U0001F44B", "[\"\U0001F44B\"]")]
  [InlineData("a\U0001F44Bb", "[\"a\", \"\U0001F44B\", \"b\"]")]
  [InlineData("hé", "[\"h\", \"é\"]")]
  [InlineData("åäö", "[\"å\", \"ä\", \"ö\"]")]
  public void Chars_KeepsEachCodePointWhole(string text, string expected)
  {
    Assert.Equal(expected + "\n", Run($"(\"{text}\" >> std.strings.chars) >> print"));
  }

  // Code points, not what a reader sees: an e followed by a combining
  // accent is two items, a precomposed é one. Graphemes would be a separate
  // function later.
  [Fact]
  public void Chars_SplitsACombiningAccentFromItsLetter()
  {
    Assert.Equal("2\n1\n", Run("(\"é\" >> std.strings.chars >> length) >> print\n(\"é\" >> std.strings.chars >> length) >> print"));
  }

  // chars and length use the same unit, so they always agree.
  [Theory]
  [InlineData("")]
  [InlineData("Hello")]
  [InlineData("héllo")]
  [InlineData("a\U0001F44Bb")]
  [InlineData("é")]
  public void CharsAndLength_Agree(string text)
  {
    Assert.Equal("true\n", Run($"(\"{text}\" >> std.strings.chars >> length == (\"{text}\" >> length)) >> print"));
  }

  [Fact]
  public void Chars_GivesStrings()
  {
    Assert.Equal("[\"a!\", \"b!\"]\n", Run("\"ab\" >> std.strings.chars >> for c { c ++ \"!\" } >> print"));
  }

  [Fact]
  public void Chars_CanBeLoopedOver()
  {
    Assert.Equal("H\ni\n", Run("\"Hi\" >> std.strings.chars >> for c { c >> print }"));
  }

  // Joining the characters again gives the string back.
  [Fact]
  public void JoinedChars_AreTheString()
  {
    Assert.Equal(
      "héllo \U0001F44B\n",
      Run("\"\" -> mut s\n\"héllo \U0001F44B\" >> std.strings.chars >> for c { s ++ c => s }\ns >> print"));
  }

  [Fact]
  public void Chars_LeavesTheStringUnchanged()
  {
    Assert.Equal("abc\n", Run("\"abc\" -> s\ns >> std.strings.chars -> cs\ns >> print"));
  }

  [Theory]
  [InlineData("std.strings.chars()", "'std.strings.chars' takes 1 argument, got 0")]
  [InlineData("std.strings.chars(\"a\", \"b\")", "'std.strings.chars' takes 1 argument, got 2")]
  public void CharsWithTheWrongNumberOfArguments_IsARuntimeError(string source, string message)
  {
    Assert.Equal(message, RunError(source).Message);
  }

  // get reads the item at an index, counting from 0, with the list first so
  // it reads well after a pipe.
  [Theory]
  [InlineData("[10, 20, 30] >> get(0)", "10")]
  [InlineData("[10, 20, 30] >> get(1)", "20")]
  [InlineData("[10, 20, 30] >> get(2)", "30")]
  [InlineData("get([10, 20, 30], 1)", "20")]
  [InlineData("[\"a\", \"b\"] >> get(1)", "b")]
  [InlineData("[[1, 2], [3]] >> get(1)", "[3]")]
  [InlineData("[1, 2] >> get(1 + 0)", "2")]
  public void Get_ReadsTheItemAtAnIndex(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Run($"({expression}) >> print"));
  }

  // Item i of a range is its start plus i, also for negative numbers.
  [Theory]
  [InlineData("(10..13) >> get(0)", "10")]
  [InlineData("(10..13) >> get(2)", "12")]
  [InlineData("(1..=3) >> get(2)", "3")]
  [InlineData("(0 - 5..0) >> get(0)", "-5")]
  [InlineData("(0 - 5..0) >> get(4)", "-1")]
  public void GetOfARange_CountsFromItsStart(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Run($"({expression}) >> print"));
  }

  // The lexer pattern: split a string once with chars, then read it by
  // position, for example to look one character ahead.
  [Fact]
  public void GetAfterChars_ReadsACharacter()
  {
    Assert.Equal(
      "b\n\U0001F44B\n",
      Run("\"ab\" >> std.strings.chars >> get(1) >> print\n\"a\U0001F44Bb\" >> std.strings.chars -> cs\ncs >> get(1) >> print"));
  }

  [Fact]
  public void Get_WorksInALoopOverTheIndices()
  {
    Assert.Equal(
      "[\"c\", \"b\", \"a\"]\n",
      Run("\"abc\" >> std.strings.chars -> cs\n0..(cs >> length) >> for i { cs >> get((cs >> length) - 1 - i) } >> print"));
  }

  [Fact]
  public void Get_LeavesTheListUnchanged()
  {
    Assert.Equal("[1, 2]\n", Run("[1, 2] -> xs\nxs >> get(0) -> first\nxs >> print"));
  }

  // An index outside the items is a runtime error with the numbers in it;
  // negative indices don't count from the end.
  [Theory]
  [InlineData("[10, 20, 30] >> get(3)", "index 3 is out of range for a list of 3 items")]
  [InlineData("[10, 20, 30] >> get(0 - 1)", "index -1 is out of range for a list of 3 items")]
  [InlineData("[7] >> get(1)", "index 1 is out of range for a list of 1 item")]
  [InlineData("[] >> get(0)", "index 0 is out of range for a list of 0 items")]
  [InlineData("(10..13) >> get(3)", "index 3 is out of range for a range of 3 items")]
  [InlineData("(1..2) >> get(1)", "index 1 is out of range for a range of 1 item")]
  [InlineData("(5..1) >> get(0)", "index 0 is out of range for a range of 0 items")]
  public void GetOutOfRange_IsARuntimeErrorAtTheCall(string source, string message)
  {
    var error = RunError(source);

    Assert.Equal(message, error.Message);
    Assert.Equal(source, Covered(source, error.Span));
  }

  // Strings are read by position through chars, so get points there.
  [Fact]
  public void GetOfAString_SuggestsChars()
  {
    Assert.Equal(
      "expected list, map or range, found string (use 'std.strings.chars' first)",
      RunError("none -> mut v\n\"abc\" => v\nv >> get(0)").Message);
  }

  [Theory]
  [InlineData("[1] >> get(\"0\")", "expected int, found string")]
  [InlineData("[1] >> get(true)", "expected int, found bool")]
  public void GetOfTheWrongKinds_IsARuntimeError(string source, string message)
  {
    Assert.Equal(message, RunError(source).Message);
  }

  [Theory]
  [InlineData("get([1])", "'get' takes 2 arguments, got 1")]
  [InlineData("get()", "'get' takes 2 arguments, got 0")]
  [InlineData("[1] >> get(0, 1)", "'get' takes 2 arguments, got 3")]
  public void GetWithTheWrongNumberOfArguments_IsARuntimeError(string source, string message)
  {
    Assert.Equal(message, RunError(source).Message);
  }

  // These natives have one shape, so the type checker knows what they take
  // and reports anything else at the argument before the program runs.
  [Theory]
  [InlineData("5 >> std.strings.chars", "expected string, found int", "5")]
  [InlineData("none >> std.strings.chars", "expected string, found none", "none")]
  [InlineData("[\"a\"] >> std.strings.chars", "expected string, found [string]", "[\"a\"]")]
  public void Chars_WithTheWrongArgumentType_IsACompileError(string source, string message, string covered)
  {
    var output = new StringWriter { NewLine = "\n" };
    var error = Assert.Single(Pipeline.Run(source, output));

    Assert.Equal(message, error.Message);
    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
    Assert.Equal("", output.ToString());
  }

  // int, length and get take only some kinds, so the type checker reports any
  // other argument before the program runs, listing what fits.
  [Theory]
  [InlineData("true >> int", "expected string or int, found bool", "true")]
  [InlineData("print >> int", "expected string or int, found fn(unknown): none", "print")]
  [InlineData("none >> int", "expected string or int, found none", "none")]
  [InlineData("(1..3) >> int", "expected string or int, found range", "(1..3)")]
  [InlineData("[1] >> int", "expected string or int, found [int]", "[1]")]
  [InlineData("true >> length", "expected string, list, range or map, found bool", "true")]
  [InlineData("print >> length", "expected string, list, range or map, found fn(unknown): none", "print")]
  [InlineData("5 >> length", "expected string, list, range or map, found int", "5")]
  [InlineData("none >> length", "expected string, list, range or map, found none", "none")]
  [InlineData("none >> get(0)", "expected list, range or map, found none", "none")]
  [InlineData("5 >> get(0)", "expected list, range or map, found int", "5")]
  [InlineData("\"abc\" >> get(0)", "expected list, range or map, found string", "\"abc\"")]
  [InlineData("fn f(x: int): int { x >> length }\n5 >> f", "expected string, list, range or map, found int", "x")]
  public void Natives_OfTheWrongKinds_AreACompileError(string source, string message, string covered)
  {
    var output = new StringWriter { NewLine = "\n" };
    var error = Assert.Single(Pipeline.Run(source, output));

    Assert.Equal(message, error.Message);
    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
    Assert.Equal("", output.ToString());
  }

  // The natives' own checks, reached through a variable the checker can't type.
  [Theory]
  [InlineData("true", "int", "expected string or int, found bool")]
  [InlineData("[1]", "int", "expected string or int, found list")]
  [InlineData("5", "length", "expected string, list, map or range, found int")]
  [InlineData("none", "length", "expected string, list, map or range, found none")]
  [InlineData("5", "get(0)", "expected list, map or range, found int")]
  public void Natives_OnTheWrongKinds_AreARuntimeError(string value, string call, string message)
  {
    var source = $"none -> mut v\n{value} => v\nv >> {call}";
    var output = new StringWriter { NewLine = "\n" };
    var error = Assert.Single(Pipeline.Run(source, output));

    Assert.Equal(message, error.Message);
    Assert.Equal($"v >> {call}", source[error.Span.Start.Index..error.Span.End.Index]);
  }
}
