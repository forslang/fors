namespace Fors.Tests;

// A condition bound to a name narrows where the name is tested, as in
// TypeScript 4.4: after `x != none -> ok`, `if ok { … }` sees x narrowed.
// Only an immutable bool is such an alias, and only immutable names are
// narrowed through it, while they are still the variable the condition
// tested.
public class ConditionAliasTests
{
  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output);
    Assert.Empty(errors);
    return output.ToString();
  }

  private static IReadOnlyList<string> Errors(string source) =>
    Pipeline.Compile(source).Diagnostics.Select(d => d.Message).ToList();

  private static string Function(string body) =>
    "fn f(x: int?, y: int?): int {\n" + body + "\n}\nf(1, 2) >> print\nf(none, 2) >> print\nf(1, none) >> print";

  [Theory]
  [InlineData("x != none -> ok\nif ok { x + 1 } else { 0 }", "2\n0\n2\n")]
  [InlineData("none != x -> ok\nif ok { x + 1 } else { 0 }", "2\n0\n2\n")]
  [InlineData("x != none && x > 0 -> positive\nif positive { x + 1 } else { 0 }", "2\n0\n2\n")]
  [InlineData("x == none -> missing\nif missing { 0 } else { x + 1 }", "2\n0\n2\n")]
  [InlineData("x == none -> missing\nif !missing { x + 1 } else { 0 }", "2\n0\n2\n")]
  [InlineData("x == none -> missing\nif missing { return 0 }\nx + 1", "2\n0\n2\n")]
  [InlineData("x != none -> ok\nif !ok { return 0 }\nx + 1", "2\n0\n2\n")]
  [InlineData("x != none -> ok\nok -> sure\nif sure { x + 1 } else { 0 }", "2\n0\n2\n")]
  [InlineData("x != none -> ok\nif ok && y != none { x + y } else { 0 }", "3\n0\n0\n")]
  [InlineData("x != none && y != none -> both\nif both { x + y } else { 0 }", "3\n0\n0\n")]
  [InlineData("x == none || y == none -> either\nif either { return 0 }\nx + y", "3\n0\n0\n")]
  [InlineData("x != none -> ok: bool\nif ok { x + 1 } else { 0 }", "2\n0\n2\n")]
  [InlineData("x != none -> ok\nwhile ok { return x + 1 }\n0", "2\n0\n2\n")]
  [InlineData("x != none -> ok\nfn(): int { if ok { x + 1 } else { 0 } }()", "2\n0\n2\n")]
  public void ABoundCondition_NarrowsWhereItIsTested(string body, string expected)
  {
    Assert.Equal(expected, Run(Function(body)));
  }

  [Fact]
  public void ABoundCondition_NarrowsAFieldPath()
  {
    const string source = """
      struct Node { value: int, next: Node? = none }
      fn second(n: Node): int {
        n.next != none -> has_next
        if has_next { n.next.value } else { 0 }
      }
      Node(value: 1, next: Node(value: 2)) >> second >> print
      Node(value: 1) >> second >> print
      """;

    Assert.Equal("2\n0\n", Run(source));
  }

  [Fact]
  public void ABoundCondition_NarrowsAtTheTopLevel()
  {
    const string source = """
      [5] >> get(0) -> first
      first != none -> found
      if found { first + 1 >> print }
      """;

    Assert.Equal("6\n", Run(source));
  }

  [Fact]
  public void ABoundCondition_NarrowsInAFunctionReadingAGlobal()
  {
    const string source = """
      [5] >> get(0) -> first
      first != none -> found
      fn show(): int { if found { first + 1 } else { 0 } }
      show() >> print
      """;

    Assert.Equal("6\n", Run(source));
  }

  // What can change between the bind and the test isn't narrowed.
  [Theory]
  [InlineData("x -> mut m\nm != none -> ok\nnone => m\nif ok { m + 1 } else { 0 }")]
  [InlineData("x -> mut m\nm != none -> ok\nif ok { m + 1 } else { 0 }")]
  [InlineData("x != none -> mut ok\nif ok { x + 1 } else { 0 }")]
  [InlineData("x != none -> ok\nnone -> x: int?\nif ok { x + 1 } else { 0 }")]
  [InlineData("x != none -> ok\n{\n  y -> x\n  if ok { x + 1 } else { 0 }\n}")]
  [InlineData("x != none || y != none -> either\nif either { x + 1 } else { 0 }")]
  [InlineData("x == none -> missing\nif missing { x + 1 } else { 0 }")]
  [InlineData("x != none -> ok\nif ok { 0 } else { x + 1 }")]
  public void WhatCanChange_IsntNarrowedThroughAName(string body)
  {
    Assert.Contains("expected int, found int?", Errors(Function(body)));
  }

  [Fact]
  public void AMutVariablesField_IsntNarrowedThroughAName()
  {
    const string source = """
      struct Node { value: int, next: Node? = none }
      fn f(n: Node): int {
        n -> mut m
        m.next != none -> has_next
        Node(value: 1) => m
        if has_next { m.next.value } else { 0 }
      }
      """;

    Assert.Contains(Pipeline.Compile(source).Diagnostics,
      d => d.Message.StartsWith("can't read 'value' of a Node? that may be none"));
  }

  [Fact]
  public void ABoolFromACall_NarrowsNothing()
  {
    Assert.Contains("expected int, found int?",
      Errors("fn has(x: int?): bool { x != none }\nfn f(x: int?): int { x >> has -> ok\nif ok { x + 1 } else { 0 } }"));
  }

  [Fact]
  public void ANarrowedName_RunsNatively()
  {
    // the native backend reads the narrowed type from the checker as it
    // does for any narrowing; the VM test above checks the meaning
    var result = Pipeline.EmitLlvm(Function("x != none && y != none -> both\nif both { x + y } else { 0 }"), "t.fors");

    Assert.Empty(result.Diagnostics);
    Assert.False(result.Refused);
  }
}
