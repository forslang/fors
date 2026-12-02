namespace Fors.Tests;

// A struct field's default may be any value built only from values: a
// literal, a list, map or tuple of them, a struct or enum case made of them.
// Each is worked out once by the file declaring the struct, so it works
// wherever the struct is made.
public sealed class StructDefaultTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-defaults-{Guid.NewGuid():N}");

  public StructDefaultTests() => Directory.CreateDirectory(_folder);

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  private static string Runs(string source, string? path = null)
  {
    var output = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run(source, output, path: path));
    return output.ToString();
  }

  private static IReadOnlyList<Diagnostic> Errors(string source) => Pipeline.Run(source, new StringWriter());

  [Fact]
  public void ADefault_MayBeAnotherStruct()
  {
    Assert.Equal("Page(left: Counter(count: 0, step: 1), right: Counter(count: 5, step: 1))\n", Runs("""
      struct Counter { count: int = 0, step: int = 1 }
      struct Page { left: Counter = Counter(), right: Counter = Counter(count: 5) }
      Page() >> print
      """));
  }

  [Fact]
  public void ADefault_MayBeACaseATupleAListOrAMap()
  {
    Assert.Equal("""
      S(color: Red, rgb: Rgb(r: 1, g: 2, b: 3), pair: (1, none), list: [Green], tags: ["a": Some(4)])

      """.ReplaceLineEndings("\n"), Runs("""
      enum Color { Red, Green, Rgb(r: int, g: int, b: int) }
      enum Maybe { Some(int), Empty }
      struct S {
        color: Color = Red,
        rgb: Color = Rgb(r: 1, g: 2, b: 3),
        pair: (int, Color?) = (1, none),
        list: [Color] = [Green],
        tags: [string: Maybe] = ["a": Some(4)],
      }
      S() >> print
      """));
  }

  [Fact]
  public void AGivenField_ReplacesItsDefault_AndTheOthersStay()
  {
    Assert.Equal("Page(left: Counter(count: 9, step: 1), right: Counter(count: 0, step: 2))\n", Runs("""
      struct Counter { count: int = 0, step: int = 1 }
      struct Page { left: Counter = Counter(), right: Counter = Counter(step: 2) }
      Page(left: Counter(count: 9)) >> print
      """));
  }

  [Fact]
  public void DefaultsWork_WhereverTheStructIsMade()
  {
    File.WriteAllText(Path.Combine(_folder, "shapes.fors"), """
      pub enum Color { Red, Rgb(r: int, g: int, b: int) }
      struct Hidden { n: int = 7 }
      pub struct Box { color: Color = Rgb(r: 1, g: 2, b: 3), hidden: Hidden = Hidden() }
      """);
    var main = Path.Combine(_folder, "main.fors");
    const string source = "use shapes\nshapes.Box() >> print\n";
    File.WriteAllText(main, source);

    Assert.Equal("Box(color: Rgb(r: 1, g: 2, b: 3), hidden: Hidden(n: 7))\n", Runs(source, main));
  }

  [Fact]
  public void AStructsDefaults_AreSharedValues()
  {
    Assert.Equal("true\n[1]\n[]\n", Runs("""
      struct S { items: [int] = [] }
      S() -> a
      S() -> b
      (a == b) >> print
      a.items >> push(1) >> print
      b.items >> print
      """));
  }

  [Fact]
  public void ADefaultThatRunsCode_IsAnError()
  {
    var error = Assert.Single(Errors("struct C { n: int = 1 + 2 }"));
    Assert.Equal("a field's default must be a value, not code to run", error.Message);
    Assert.Equal("a literal, or a list, map, tuple, struct or case made of them", error.Hint);
  }

  [Fact]
  public void DefaultsThatWouldNeverFinish_AreAnError()
  {
    var errors = Errors("""
      struct A { b: B? = B() }
      struct B { a: A? = A() }
      struct M { next: M? = M() }
      """);

    Assert.Equal(3, errors.Count);
    Assert.All(errors, e => Assert.StartsWith("making this default makes", e.Message));
  }

  [Fact]
  public void ADefaultGivingTheFieldThatLeadsBack_Finishes()
  {
    Assert.Equal("L(next: L(next: none))\nOk(a: A(b: none))\n", Runs("""
      struct L { next: L? = L(next: none) }
      struct A { b: B? = B() }
      struct B { a: A? = none }
      struct Ok { a: A? = A(b: none) }
      L() >> print
      Ok() >> print
      """));
  }
}
