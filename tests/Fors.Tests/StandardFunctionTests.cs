namespace Fors.Tests;

// map, filter, all and any, the standard library's first functions written
// in Fors (Std/lists.fors) rather than as natives. The compiler compiles
// them into a program that names them; the type checker and the editor see
// them as generic natives.
public class StandardFunctionTests
{
  private const string Helpers = """
    use std.lists
    fn is_even(n: int): bool { n % 2 == 0 }
    fn double(n: int): int { n * 2 }

    """;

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

  private static (string Message, string Covered) Error(string source)
  {
    var error = Assert.Single(RunWithDiagnostics(source).Diagnostics);
    return (error.MessageWithHint, source[error.Span.Start.Index..error.Span.End.Index]);
  }

  [Theory]
  [InlineData("[1, 2, 3] >> lists.map(double)", "[2, 4, 6]")]
  [InlineData("[\"1\", \"22\"] >> lists.map(int)", "[1, 22]")]
  [InlineData("[\"ab\", \"c\"] >> lists.map(length)", "[2, 1]")]
  [InlineData("[] >> lists.map(double)", "[]")]
  [InlineData("[1, 2, 3, 4] >> lists.filter(is_even)", "[2, 4]")]
  [InlineData("[1, 3] >> lists.filter(is_even)", "[]")]
  [InlineData("[1, 2, 3] >> lists.all(is_even)", "false")]
  [InlineData("[2, 4] >> lists.all(is_even)", "true")]
  [InlineData("[] >> lists.all(is_even)", "true")]
  [InlineData("[1, 2, 3] >> lists.any(is_even)", "true")]
  [InlineData("[1, 3] >> lists.any(is_even)", "false")]
  [InlineData("[] >> lists.any(is_even)", "false")]
  [InlineData("[1, 2, 3, 4] >> lists.filter(is_even) >> lists.map(double) >> lists.sum", "12")]
  [InlineData("std.lists.map([1], double)", "[2]")]
  public void TheFunctions_GiveTheirResults(string expression, string expected)
  {
    Assert.Equal($"{expected}\n", Run($"{Helpers}{expression} >> print"));
  }

  // One result for each item, a none one included, unlike a `for`.
  [Fact]
  public void Map_KeepsNoneResults()
  {
    Assert.Equal("a\nb\n[none, none]\n", Run("use std.lists\n[\"a\", \"b\"] >> lists.map(print) >> print"));
    Assert.Equal("[none, 7, 3]\n", Run("[1, 7, 3] >> std.lists.map(fn(x) { if x > 2 { x } }) >> print"));
  }

  [Theory]
  [InlineData("all", "1\nfalse\n")]
  [InlineData("any", "1\n2\ntrue\n")]
  public void AllAndAny_StopAtTheFirstItemThatDecides(string name, string expected)
  {
    var source = $$"""
      use std.lists
      fn even_loudly(n: int): bool {
        n >> print
        n % 2 == 0
      }
      [1, 2, 3, 4] >> lists.{{name}}(even_loudly) >> print
      """;

    Assert.Equal(expected, Run(source));
  }

  [Fact]
  public void TheFunctions_WorkThroughEveryUse()
  {
    const string source = """
      use std.lists.{map, filter -> keep}
      use std.lists.all
      fn is_even(n: int): bool { n % 2 == 0 }
      [1, 2] >> map(is_even) >> print
      [1, 2] >> keep(is_even) >> print
      [2] >> all(is_even) >> print
      """;

    Assert.Equal("[false, true]\n[2]\ntrue\n", Run(source));
  }

  // The bodies see only the prelude and their module: a program's own
  // length, as a function or as a variable, can't change what they do. (No
  // body calls length since all and any use return, so this guards the
  // scope for the functions to come.)
  [Theory]
  [InlineData("fn length(x: int): int { 99 }")]
  [InlineData("99 -> length")]
  public void TheProgramsNames_DontReachIntoTheBodies(string definition)
  {
    var source = $"{Helpers}{definition}\n[2, 4] >> lists.all(is_even) >> print\n[1] >> lists.any(is_even) >> print";

    Assert.Equal("true\nfalse\n", Run(source));
  }

  // A program may still have its own map: the standard one lives only
  // under std.lists, until a use brings it in.
  [Fact]
  public void AProgramsOwnMap_IsItsOwn()
  {
    const string source = """
      fn map[T, U](items: [T], run: fn(T): U): [U] { [] }
      fn double(n: int): int { n * 2 }
      [1] >> map(double) >> print
      [1] >> std.lists.map(double) >> print
      """;

    Assert.Equal("[]\n[2]\n", Run(source));
  }

  [Fact]
  public void UsingMapNextToAnOwnMap_IsAlreadyDefined()
  {
    Assert.Equal("'map' is already defined",
      Error("use std.lists.map\nfn map(x: int): int { x }").Message);
  }

  [Fact]
  public void ABareName_SuggestsTheModule()
  {
    Assert.Equal(("'filter' is not defined (did you mean 'std.lists.filter' or 'std.maps.filter'?)", "filter"),
      Error("fn odd(n: int): bool { n % 2 == 1 }\n[1] >> filter(odd)"));
  }

  // Types: generic like any native, so the result is known and arguments
  // are checked.
  [Theory]
  [InlineData("([\"1\"] >> lists.map(int)) ++ [\"a\"]", "expected [int], found [string]", "[\"a\"]")]
  [InlineData("[1] >> lists.filter(double)", "expected fn(int): bool, found fn(int): int", "double")]
  [InlineData("[\"a\"] >> lists.map(double)", "expected fn(string): int, found fn(int): int", "double")]
  [InlineData("5 >> lists.all(is_even)", "expected list, found int", "5")]
  [InlineData("([1] >> lists.any(is_even)) + 1", "expected int, found bool", "([1] >> lists.any(is_even))")]
  public void TheFunctions_AreTypeChecked(string expression, string message, string covered)
  {
    Assert.Equal((message, covered), Error(Helpers + expression));
  }

  // A runtime error inside a standard function's own code is reported at
  // the program's call, since its instructions have no place in the program.
  [Fact]
  public void AnErrorInsideTheBody_IsReportedAtTheCall()
  {
    const string source = "use std.lists\nnone -> mut f\n5 => f\n[1] >> lists.map(f)";

    Assert.Equal(("expected function, found int", "[1] >> lists.map(f)"), Error(source));
  }

  // An error in the function passed in stays in that function.
  [Fact]
  public void AnErrorInThePassedFunction_IsReportedThere()
  {
    const string source = "use std.lists\nfn bad(n: int): int { n / 0 }\n[1] >> lists.map(bad)";

    Assert.Equal(("division by zero", "n / 0"), Error(source));
  }

  // The use-before-bind check follows a function passed to map.
  [Fact]
  public void APassedFunction_IsCheckedForUseBeforeBind()
  {
    const string source = "use std.lists\nfn add(n: int): int { n + limit }\n[1] >> lists.map(add)\n1 -> limit";

    Assert.Equal(("'add' uses 'limit' before it is bound", "add"), Error(source));
  }

  // Only a program that names one of them gets them compiled in.
  [Fact]
  public void AProgramThatNamesNone_CompilesWithoutThem()
  {
    Assert.DoesNotContain("<fn map>", Pipeline.Compile("1 >> print").Disassembly);
    Assert.Contains("<fn map>", Pipeline.Compile("[1] >> std.lists.map(string)").Disassembly);
  }

  // Each function comes in only when named, so a variable named like one
  // of them brings in that one alone.
  [Fact]
  public void AProgramGetsOnlyTheFunctionsItNames()
  {
    var disassembly = Pipeline.Compile("[1] >> std.lists.map(string)\n5 -> filter").Disassembly;

    Assert.Contains("<fn map>", disassembly);
    Assert.Contains("<fn filter>", disassembly);
    Assert.DoesNotContain("<fn all>", disassembly);
    Assert.DoesNotContain("<fn any>", disassembly);
  }

  // A built file carries them, so it runs without reading the Std folder.
  [Fact]
  public void ABuiltFile_CarriesThem()
  {
    var built = Pipeline.Build(Helpers + "[1, 2] >> lists.filter(is_even) >> print", "prog.fors");
    Assert.Empty(built.Diagnostics);

    var output = new StringWriter { NewLine = "\n" };
    var result = Pipeline.RunBytecode(built.Bytes, output);

    Assert.Empty(result.Diagnostics);
    Assert.Equal("[2]\n", output.ToString());
  }

  // The editor sees them as built-ins: hover at a call shows the types.
  [Fact]
  public void HoverAtACall_ShowsTheTypes()
  {
    var call = Assert.Single(Pipeline.Analyze(Helpers + "[\"1\"] >> lists.map(int)").NativeCalls);

    Assert.Equal("fn map(items: [string], run: fn(string): int): [int]", call.Detail);
    Assert.StartsWith("Gives a new list with `run` applied to every item, one result for each:", call.Documentation);
  }
}
