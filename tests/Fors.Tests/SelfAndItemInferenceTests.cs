namespace Fors.Tests;

// `Self` stands for an impl's type in its bodies as in its signatures, and
// a list's or map's items get the item type expected where the literal
// goes, so lambdas among them can leave their types out.
public class SelfAndItemInferenceTests
{
  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output);
    Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => e.Message)));
    return output.ToString();
  }

  private static IReadOnlyList<string> Errors(string source) =>
    [.. Pipeline.Compile(source).Diagnostics.Select(d => d.Message)];

  private const string Trait = """
    trait Grow { fn grow(value: Self): Self }
    struct Box { n: int }

    """;

  [Fact]
  public void Self_InAnImplsBody_IsItsType()
  {
    Assert.Equal("Box(n: 3)\n", Run(Trait + """
      impl Grow for Box {
        fn grow(b: Self): Self {
          fn(x: Self): Self { x with(n: x.n + 1) } -> step
          b with(n: b.n + 1) -> once: Self
          fn twice(x: Self): Self { x >> step }
          once >> twice
        }
      }
      Box(n: 1) >> grow >> print
      """));
  }

  [Fact]
  public void Self_InAConditionalImplsBody_KeepsItsTypeParameters()
  {
    Assert.Equal("[2, 3]\n", Run("""
      trait Grow { fn grow(value: Self): Self }
      impl Grow for int { fn grow(n: int): int { n + 1 } }
      impl[T: Grow] Grow for [T] {
        fn grow(items: Self): Self { items >> std.lists.map(fn(i: T): T { i >> grow }) -> grown: Self
        grown }
      }
      [1, 2] >> grow >> print
      """));
  }

  [Fact]
  public void Self_OutsideAnImpl_IsStillUnknown()
  {
    Assert.Contains("unknown type 'Self'", Errors("fn(x: Self) { x } -> f"));
  }

  [Fact]
  public void ALambdaInAList_TakesItsTypesFromTheReturnType()
  {
    Assert.Equal("[2, 10]\n", Run("""
      fn steps(): [fn(int): int] { [fn(n) { n + 1 }, fn(n) { n * 10 }] }
      steps() >> std.lists.map(fn(f) { 1 >> f }) >> print
      """));
  }

  [Fact]
  public void ALambdaInATupleInAList_TakesItsTypesFromTheAnnotation()
  {
    Assert.Equal("6\n", Run("""
      [("double", fn(n) { n * 2 })] -> named: [(string, fn(int): int)]
      named >> get(0) ?>> then pair { 3 >> pair.1 } >> expect("a step") >> print
      """));
  }

  [Fact]
  public void ALambdaInAMap_TakesItsTypesFromTheAnnotation()
  {
    Assert.Equal("4\n", Run("""
      ["inc": fn(n) { n + 1 }] -> table: [string: fn(int): int]
      table >> get("inc") >> expect("inc") -> inc
      3 >> inc >> print
      """));
  }

  [Fact]
  public void AnOptionalList_PassesItsItemTypeOn()
  {
    Assert.Equal("[2]\n", Run("""
      [fn(n) { n + 1 }] -> maybe: [fn(int): int]?
      if maybe -> fs { fs >> std.lists.map(fn(f) { 1 >> f }) >> print }
      """));
  }

  [Fact]
  public void AnItemOfTheWrongType_IsStillReported()
  {
    Assert.Contains("expected int, found string", Errors("[1, \"a\"] -> xs: [int]"));
  }
}
