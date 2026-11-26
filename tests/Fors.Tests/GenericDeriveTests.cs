namespace Fors.Tests;

// Deriving a trait for a struct or enum with type parameters: `struct
// Page[T]: Show` is `impl[T: Show] Show for Page[T] {}`, a conditional impl
// in which each type parameter has the trait too (as Rust's derives do), so
// a Page of something that is Show is Show. A conditional impl gets its
// trait's default bodies as any impl does: a plain one through a function
// passing the impl's dictionary, made of those its type parameters were
// given; one that reads Self while compiling (Jsonable's) copied once for
// Page[T] by the trait's module, seeing T with its trait.
public class GenericDeriveTests
{
  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output);
    Assert.Empty(errors);
    return output.ToString();
  }

  private static string[] Errors(string source) => [.. Pipeline.Compile(source).Diagnostics.Select(d => d.Message)];

  private const string Pages = """
    use std.json
    struct Article: json.Jsonable { title: string }
    struct Page[T]: json.Jsonable { items: [T], total: int, next: T? = none }

    """;

  [Fact]
  public void AGenericStruct_IsJsonable()
  {
    Assert.Equal("{\"items\":[{\"title\":\"a\"}],\"next\":null,\"total\":1}\n",
      Run(Pages + "Page(items: [Article(title: \"a\")], total: 1) >> json.encode >> print"));
  }

  [Fact]
  public void AGenericStruct_IsReadBack()
  {
    const string source = Pages + """
      "\{\"items\":[\{\"title\":\"x\"}],\"total\":3,\"next\":\{\"title\":\"n\"}}" >> json.decode
        -> page: Result[Page[Article], json.JsonError]
      page >> print
      "\{\"items\":[\"no\"],\"total\":1}" >> json.decode -> ints: Result[Page[int], json.JsonError]
      ints >> print
      """;

    Assert.Equal(
      "Ok(Page(items: [Article(title: \"x\")], total: 3, next: Article(title: \"n\")))\n"
      + "Err(JsonError(message: \"items[0]: expected an int, found text\", line: none, column: none))\n",
      Run(source));
  }

  [Fact]
  public void GenericTypes_Nest_AndPassThroughGenericFunctions()
  {
    const string source = Pages + """
      fn encoded[T: json.Jsonable](value: T): string { value >> json.encode }
      Page(items: [Page(items: [1, 2], total: 2)], total: 1) >> encoded >> print
      """;

    Assert.Equal("{\"items\":[{\"items\":[1,2],\"next\":null,\"total\":2}],\"next\":null,\"total\":1}\n", Run(source));
  }

  [Fact]
  public void AGenericEnum_WithSeveralTypeParameters_IsJsonable()
  {
    const string source = """
      use std.json
      enum Either[L, R]: json.Jsonable { Left(L), Right(value: R), Neither }
      [Left(1), Right(value: "r"), Neither] -> eithers: [Either[int, string]]
      eithers >> json.encode -> text
      text >> print
      text >> json.decode -> back: Result[[Either[int, string]], json.JsonError]
      back >> print
      "\{\"type\":\"Other\"}" >> json.decode -> other: Result[Either[int, int], json.JsonError]
      other >> print
      """;

    Assert.Equal(
      "[{\"type\":\"Left\",\"values\":[1]},{\"type\":\"Right\",\"value\":\"r\"},{\"type\":\"Neither\"}]\n"
      + "Ok([Left(1), Right(value: \"r\"), Neither])\n"
      + "Err(JsonError(message: \"type: \\\"Other\\\" isn't a Either\", line: none, column: none))\n",
      Run(source));
  }

  [Fact]
  public void ATypeArgumentWithoutTheTrait_IsAnError()
  {
    const string source = """
      use std.json
      struct Thing { x: int }
      struct Box[T]: json.Jsonable { value: T }
      Box(value: Thing(x: 1)) >> json.encode >> print
      """;

    Assert.Contains("Thing doesn't implement Jsonable, which 'encode' needs", Errors(source));
  }

  [Fact]
  public void ATraitsPlainDefaults_AreDerivedForAGenericType()
  {
    const string source = """
      trait Named {
        fn name(_value: Self): string { "thing" }
        fn describe(value: Self): string { "a {value >> name}" }
      }
      impl Named for int { fn name(_value: int): string { "number" } }
      struct Wrapper[T]: Named { inner: T }
      Wrapper(inner: 3) >> describe >> print
      fn twice[T: Named](value: T): string { (value >> describe) ++ ", " ++ (value >> describe) }
      Wrapper(inner: Wrapper(inner: 1)) >> twice >> print
      """;

    Assert.Equal("a thing\na thing, a thing\n", Run(source));
  }

  [Fact]
  public void AReflectingDefault_IsDerivedForAGenericType()
  {
    const string source = """
      use std.reflect
      use std.strings
      trait Describe {
        fn show(value: Self): string {
          reflect.fields(Self) >> for field {
            "{field.name}: {value >> reflect.get(field)}"
          } -> parts
          "{reflect.name(Self)}({parts >> strings.join(", ")})"
        }
      }
      struct Point: Describe { x: int, y: int }
      struct Labeled[T]: Describe { label: string, value: T }
      Labeled(label: "p", value: Point(x: 1, y: 2)) >> show >> print
      """;

    Assert.Equal("Labeled(label: p, value: Point(x: 1, y: 2))\n", Run(source));
    Assert.Contains("[int] doesn't implement Describe, which 'show' needs",
      Errors(source + "\nLabeled(label: \"q\", value: [1]) >> show >> print"));
  }

  [Fact]
  public void AHandWrittenConditionalImpl_GetsTheTraitsDefaults()
  {
    const string source = """
      trait Show {
        fn show(value: Self): string
        fn shout(value: Self): string { (value >> show) ++ "!" }
      }
      impl Show for int { fn show(value: int): string { "{value}" } }
      struct Box[T] { item: T }
      impl[T: Show] Show for Box[T] { fn show(value: Box[T]): string { "Box({value.item >> show})" } }
      Box(item: 3) >> shout >> print
      [Box(item: 1), Box(item: 2)] >> std.lists.map(shout) >> print
      """;

    Assert.Equal("Box(3)!\n[\"Box(1)!\", \"Box(2)!\"]\n", Run(source));
  }

  [Fact]
  public void AGenericType_DerivesInAModule_ForAnotherFile()
  {
    var folder = Directory.CreateTempSubdirectory("fors-generic-derive").FullName;
    try
    {
      File.WriteAllText(Path.Combine(folder, "shapes.fors"), """
        use std.json
        pub struct Page[T]: json.Jsonable + Ordered { total: int, items: [T] }
        pub struct Item: json.Jsonable + Ordered { id: int }
        """);
      var main = Path.Combine(folder, "main.fors");
      const string source = """
        use shapes.{Page, Item}
        use std.json
        Page(total: 2, items: [Item(id: 1)]) -> page
        page >> json.encode >> print
        (page < Page(total: 3, items: [])) >> print
        """;
      File.WriteAllText(main, source);
      var output = new StringWriter { NewLine = "\n" };

      Assert.Empty(Pipeline.Run(source, output, path: main));
      Assert.Equal("{\"items\":[{\"id\":1}],\"total\":2}\ntrue\n", output.ToString());
    }
    finally
    {
      Directory.Delete(folder, true);
    }
  }
}
