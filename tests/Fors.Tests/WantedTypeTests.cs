namespace Fors.Tests;

// The type wanted where a value goes reaches into an if's branches and
// through `?`, so a call whose type parameter only that tells (a trait's
// `from_json`, a generic `empty()`) knows it there too.
public sealed class WantedTypeTests
{
  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output);
    Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => e.MessageWithHint)));
    return output.ToString();
  }

  [Fact]
  public void TheWantedType_ReachesThroughATry()
  {
    Assert.Equal("Ok(A(x: 3))\n", Run("""
      use std.json
      struct A: json.Jsonable { x: int }
      fn read(text: string): Result[A, json.JsonError] {
        text >> json.parse? >> json.from_json("")? -> a: A
        Ok(a)
      }
      "\{\"x\": 3}" >> read >> print
      """));
  }

  [Fact]
  public void TheWantedType_ReachesIntoAnIfsBranches()
  {
    Assert.Equal("Ok([1, 2])\nOk([])\n", Run("""
      use std.json
      fn pick(flag: bool, text: string): Result[[int], json.JsonError] {
        text >> json.parse? -> j
        if flag { json.from_json(j, "")? } else { [] } -> xs: [int]
        Ok(xs)
      }
      true >> pick("[1, 2]") >> print
      false >> pick("[1, 2]") >> print
      """));
  }

  [Fact]
  public void AnOptionalFunction_WantsAnOptional()
  {
    Assert.Equal("none\n", Run("""
      fn nothing[T](): T? { none }
      fn first(): int? {
        nothing()? -> n: int
        n + 1
      }
      first() >> print
      """));
  }
}
