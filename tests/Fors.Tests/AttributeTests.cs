using Fors.Syntax;

namespace Fors.Tests;

// Attributes: `@Range(min: 13)` before a declaration is a value of the
// struct it names, checked as its creation and holding only values. They
// do nothing by themselves (std.reflect reads them).
public class AttributeTests
{
  private const string Kinds = """
    struct Mark {}
    struct Range { min: int = 0, max: int = 100 }
    enum Case { Camel, Snake }
    struct Keys { case: Case, names: [string: string] = [:] }

    """;

  private static IReadOnlyList<string> Errors(string source) =>
    [.. Pipeline.Compile(Kinds + source).Diagnostics.Select(d => d.Message)];

  private static string Printed(string source)
  {
    var parsed = Pipeline.Parse(source);
    Assert.Empty(parsed.Diagnostics);
    return Printer.Print(parsed.Program);
  }

  [Fact]
  public void Attributes_GoOnEveryKindOfDeclaration()
  {
    const string source = """
      @Keys(case: Camel)
      struct S {
        @Mark @Range(min: 13)
        age: int
      }
      @Mark
      enum E { @Mark A, B }
      @Range(max: 5)
      fn f(@Mark x: int): int {
        @Mark
        fn inner(@Mark y: int): int { y }
        fn(@Mark z: int): int { z }(x) >> inner
      }
      @Mark
      type Alias = int
      @Mark
      trait T { @Mark fn t(value: Self): int }
      @Mark
      impl T for S { @Mark fn t(value: S): int { 0 } }
      @Mark
      test "it" { }
      """;

    Assert.Empty(Errors(source));
    var printed = Printed(Kinds + source);
    Assert.Contains("(@Keys (case: Camel)) (struct S ((@Mark) (@Range (min: 13)) (age int)))", printed);
    Assert.Contains("(@Mark) (enum E ((@Mark) A B))", printed);
    Assert.Contains("(@Range (max: 5)) (fn f ((@Mark) (x int))", printed);
    Assert.Contains("(@Mark) (test \"it\"", printed);
  }

  [Fact]
  public void Attributes_ChangeNothingWhenTheProgramRuns()
  {
    var output = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run(Kinds + """
      struct S { @Range(min: 13) age: int }
      @Mark
      fn f(@Mark x: int): int { x * 2 }
      S(age: 1) >> print
      3 >> f >> print
      """, output));
    Assert.Equal("S(age: 1)\n6\n", output.ToString());
  }

  [Theory]
  [InlineData("@Nope\nfn a() {}", "unknown attribute 'Nope'")]
  [InlineData("@Case\nfn a() {}", "'Case' isn't a struct, so it can't be an attribute")]
  [InlineData("@Range(mn: 1)\nfn a() {}", "Range has no field 'mn'")]
  [InlineData("@Range(min: \"x\")\nfn a() {}", "expected int, found string")]
  [InlineData("@Keys\nfn a() {}", "Keys is missing field 'case'")]
  [InlineData("@Range(min: 1 + 2)\nfn a() {}", "an attribute holds only values (text, numbers, lists, maps, tuples, structs and cases)")]
  [InlineData("fn g(): int { 1 }\n@Range(min: g())\nfn a() {}", "an attribute holds only values (text, numbers, lists, maps, tuples, structs and cases)")]
  public void AWrongAttribute_IsReported(string source, string message)
  {
    Assert.Contains(message, Errors(source));
  }

  [Fact]
  public void AnAttributeBeforeAStatement_IsReported()
  {
    var parsed = Pipeline.Parse("struct Mark {}\n@Mark\n5 -> x");

    Assert.Equal(["an attribute goes before a declaration (a function, struct, enum, trait, impl, type or test)"],
      parsed.Diagnostics.Select(d => d.Message));
  }

  [Fact]
  public void ValuesOfEveryKind_AreAllowed()
  {
    Assert.Empty(Errors("""
      struct All { n: int, f: float, s: string, b: bool, o: int?, l: [int], m: [string: int], t: (int, string), r: Range, c: Case }
      @All(n: -1, f: -2.5, s: "x", b: true, o: none, l: [1, 2], m: ["a": 1], t: (1, "a"), r: Range(min: 1), c: Snake)
      fn a() {}
      """));
  }

  [Fact]
  public void AnAttributesName_IsTheStruct()
  {
    var source = Kinds + "@Range(min: 1)\nfn a() {}";
    var analysis = Pipeline.Analyze(source);
    var at = source.IndexOf("@Range", StringComparison.Ordinal) + 1;

    var symbol = analysis.Symbols.First(s => s.Span.Start.Index == at);
    Assert.Equal("Range", symbol.Name);
    Assert.Equal(SymbolKind.Struct, symbol.Kind);
  }

  [Fact]
  public void TheFormatter_KeepsTheNameNextToTheAt()
  {
    var result = Pipeline.Format("struct Mark {}\nstruct S {\n  @ Mark  @Mark\n  x: int\n}\nfn f( @Mark y: int) { }\n");

    Assert.Equal("struct Mark {}\nstruct S {\n  @Mark @Mark\n  x: int\n}\nfn f(@Mark y: int) {}\n", result.Text);
  }
}
