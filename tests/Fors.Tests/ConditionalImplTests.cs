namespace Fors.Tests;

// Conditional impls: `impl[T: Show] Show for [T]` is an impl for every list
// whose items are Show, found by the type's shape; a call through it gets
// the items' own impl, also inside a generic function.
public class ConditionalImplTests
{
  private const string Show = """
    trait Show { fn show(value: Self): string }
    impl Show for int { fn show(n: int): string { "#{n}" } }
    impl[T: Show] Show for [T] {
      fn show(items: [T]): string { "[" ++ (items >> std.lists.map(fn(i: T): string { i >> show }) >> std.strings.join(", ")) ++ "]" }
    }
    impl[T: Show] Show for T? {
      fn show(value: T?): string { if value -> v { "some " ++ (v >> show) } else { "nothing" } }
    }

    """;

  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(Show + source, output);
    Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => e.Message)));
    return output.ToString();
  }

  private static IReadOnlyList<string> Errors(string source) =>
    [.. Pipeline.Compile(Show + source).Diagnostics.Select(d => d.Message)];

  [Fact]
  public void ACall_GoesThroughTheImplForItsShape()
  {
    Assert.Equal("[#1, #2]\n[[#1], [#2, #3]]\n", Run("[1, 2] >> show >> print\n[[1], [2, 3]] >> show >> print"));
  }

  [Fact]
  public void AnOptional_HasAnImplOfItsOwn()
  {
    Assert.Equal("some #5\n[some #5, nothing]\n", Run("5 -> some: int?\nsome >> show >> print\n[some, none] >> show >> print"));
  }

  [Fact]
  public void AGenericFunction_GetsTheImplAsADictionary()
  {
    Assert.Equal("[#1, #2] [#1, #2]\n", Run("""
      fn twice[T: Show](x: T): string { (x >> show) ++ " " ++ (x >> show) }
      [1, 2] >> twice >> print
      """));
  }

  [Fact]
  public void AGenericFunctionsOwnParameter_MakesTheInnerDictionary()
  {
    Assert.Equal("[#3]\n", Run("""
      fn listed[T: Show](x: T): string { [x] >> show }
      3 >> listed >> print
      """));
  }

  [Fact]
  public void ATypeWhoseItemsLackTheTrait_IsReported()
  {
    Assert.Contains(Errors("[\"a\"] >> show >> print"), e => e.StartsWith("string doesn't implement Show", StringComparison.Ordinal));
  }

  [Fact]
  public void ATypeParameterOutsideTheType_IsAnError()
  {
    var errors = Errors("impl[U: Show] Show for bool { fn show(b: bool): string { \"\" } }");

    Assert.Contains("'U' isn't in the impl's type, so nothing tells what it is", errors);
  }

  [Fact]
  public void TwoImplsForOneShape_AreReported()
  {
    var errors = Errors("impl[U: Show] Show for [U] { fn show(items: [U]): string { \"\" } }");

    Assert.Contains("[U] already implements Show", errors);
  }

  [Fact]
  public void TheParser_KeepsTheTypeParameters()
  {
    var parsed = Pipeline.Parse("impl[T: Show] Show for [T] { fn show(items: [T]): string { \"\" } }");

    Assert.Empty(parsed.Diagnostics);
    Assert.StartsWith("(impl [(T Show)] Show [T]", Fors.Syntax.Printer.Print(parsed.Program.Impls[0]));
  }

  // json's impls for lists, maps, optionals, sets and tuples.
  [Fact]
  public void JsonsImpls_CoverTheCollections()
  {
    const string source = """
      use std.json
      struct Point: json.Jsonable { x: int, y: int }
      ["articles": [Point(x: 1, y: 2)]] >> json.encode >> print
      (1, "a", true) >> json.encode >> print
      [3, 1] >> Set >> json.encode >> print
      "[1, null, 3]" >> json.decode -> optionals: Result[[int?], json.JsonError]
      optionals >> print
      "\{\"a\": [1, 2]}" >> json.decode -> nested: Result[[string: [int]], json.JsonError]
      nested >> print
      "[1, \"x\"]" >> json.decode -> bad: Result[[int], json.JsonError]
      bad >> print
      """;

    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output);
    Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => e.Message)));
    Assert.Equal(
      "{\"articles\":[{\"x\":1,\"y\":2}]}\n[1,\"a\",true]\n[1,3]\nOk([1, none, 3])\nOk([\"a\": [1, 2]])\n"
      + "Err(JsonError(message: \"[1]: expected an int, found text\", line: none, column: none))\n",
      output.ToString());
  }
}
