namespace Fors.Tests;

// A generic function using its type parameter as a value is copied for each
// type it is called with: loops over std.reflect.fields(T) unroll, `if`s on
// what is known while compiling keep the branch they take, and reflection
// turns into what it describes, so each copy is typed for its own fields.
public sealed class ComptimeTests : IDisposable
{
  private readonly string _folder = Directory.CreateTempSubdirectory("fors-comptime-").FullName;

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  private static string Run(string source, string? path = null)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output, path: path);
    Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.Span.Start.Line}:{e.Span.Start.Column} {e.MessageWithHint}")));
    return output.ToString();
  }

  private static IReadOnlyList<string> Errors(string source) =>
    [.. Pipeline.Compile(source).Diagnostics.Select(d => d.Message)];

  private const string Validation = """
    use std.reflect
    use std.strings

    struct NotBlank {}
    struct Range { min: int = 0, max: int = 100 }
    struct Problem { field: string, message: string }

    fn check[T](value: T): [Problem] {
      [] -> mut problems: [Problem]
      reflect.fields(T) >> for field {
        if field >> reflect.has(NotBlank) {
          if (value >> reflect.get(field) >> strings.trim) == "" {
            problems >> push(Problem(field: field.name, message: "can't be blank")) => problems
          }
        }

        if field >> reflect.attribute(Range) -> range {
          value >> reflect.get(field) -> v
          if v < range.min || v > range.max {
            problems >> push(Problem(field: field.name, message: "between {range.min} and {range.max}")) => problems
          }
        }
      }

      problems
    }

    """;

  [Fact]
  public void AttributesAreRead_ForEachType()
  {
    Assert.Equal("""
      [Problem(field: "name", message: "can't be blank"), Problem(field: "age", message: "between 13 and 150")]
      []
      [Problem(field: "user", message: "can't be blank"), Problem(field: "tries", message: "between 0 and 100")]

      """, Run(Validation + """
      struct SignUp {
        @NotBlank
        name: string
        @Range(min: 13, max: 150)
        age: int
        newsletter: bool = false
      }

      struct Login {
        @NotBlank
        user: string
        @Range
        tries: int
      }

      SignUp(name: " ", age: 9) >> check >> print
      SignUp(name: "Ada", age: 36) >> check >> print
      Login(user: "", tries: 101) >> check >> print
      """));
  }

  [Fact]
  public void AnUnrolledLoop_GivesItsRoundsValues()
  {
    Assert.Equal("[\"x\", \"label\"]\nP: x=1, label=a\n", Run("""
      use std.reflect
      use std.strings

      fn names[T](value: T): [string] { reflect.fields(T) >> for field { field.name } }

      fn describe[T](value: T): string {
        reflect.fields(T) >> for field { "{field.name}={value >> reflect.get(field)}" } -> parts
        "{reflect.name(T)}: {parts >> strings.join(", ")}"
      }

      struct P { x: int, label: string }
      P(x: 1, label: "a") >> names >> print
      P(x: 1, label: "a") >> describe >> print
      """));
  }

  [Fact]
  public void AnUnrolledLoop_LeavesOutRoundsGivingNone_AsAnyForDoes()
  {
    Assert.Equal("[\"count\"]\n[]\n", Run("""
      use std.reflect

      # the int fields' names, or none for the others
      fn ints[T](value: T): [string] {
        reflect.fields(T) >> for field {
          if reflect.name(field.type) == "int" { field.name }
        } -> found
        found
      }

      # none every round
      fn nothing[T](value: T): [string] {
        reflect.fields(T) >> for field { none } -> none_at_all
        none_at_all ++ []
      }

      struct P { label: string, count: int, ok: bool }
      P(label: "a", count: 1, ok: true) >> ints >> print
      P(label: "a", count: 1, ok: true) >> nothing >> print
      """));
  }

  [Fact]
  public void ALibraryInAModule_IsCopiedThere()
  {
    File.WriteAllText(Path.Combine(_folder, "fors.project"), "Project(name: \"v\")");
    File.WriteAllText(Path.Combine(_folder, "validation.fors"), Validation
      .Replace("struct NotBlank", "pub struct NotBlank").Replace("struct Range", "pub struct Range")
      .Replace("struct Problem", "pub struct Problem").Replace("fn check", "pub fn check"));

    Assert.Equal("""
      [Problem(field: "name", message: "can't be blank")]
      [Problem(field: "age", message: "between 13 and 100")]

      """, Run("""
      use validation
      use validation.{check, NotBlank}

      struct SignUp {
        @NotBlank
        name: string
        @validation.Range(min: 13)
        age: int
      }

      SignUp(name: "", age: 20) >> validation.check >> print
      SignUp(name: "Ada", age: 7) >> check >> print
      """, Path.Combine(_folder, "main.fors")));
  }

  [Fact]
  public void TheModulesUses_AreUsedByAReflectingFunction()
  {
    File.WriteAllText(Path.Combine(_folder, "fors.project"), "Project(name: \"v\")");
    File.WriteAllText(Path.Combine(_folder, "validation.fors"), Validation
      .Replace("struct NotBlank", "pub struct NotBlank").Replace("struct Range", "pub struct Range")
      .Replace("struct Problem", "pub struct Problem").Replace("fn check", "pub fn check"));

    var result = Pipeline.Compile("use validation\nstruct S { x: int }\nS(x: 1) >> validation.check >> print",
      path: Path.Combine(_folder, "main.fors"));

    Assert.Empty(result.Diagnostics);
    Assert.Empty(result.Warnings);
  }

  [Fact]
  public void AStructsOwnAttributes_AreRead()
  {
    Assert.Equal("users\n(none)\n", Run("""
      use std.reflect
      struct Table { name: string }
      fn table[T](value: T): string {
        if reflect.attribute(T, Table) -> t { t.name } else { "(none)" }
      }
      @Table(name: "users")
      struct User { id: int }
      struct Note { text: string }
      User(id: 1) >> table >> print
      Note(text: "") >> table >> print
      """));
  }

  [Fact]
  public void AReflectingBody_IsCheckedBeforeItIsCalled()
  {
    var errors = Errors(Validation.Replace("problems >> push(Problem(field: field.name, message: \"can't be blank\")) => problems",
      "problems >> pushh(1) => problems"));

    Assert.Equal(["'pushh' is not defined"], errors);
  }

  [Fact]
  public void AMistakeSeenInEveryCopy_IsReportedOnce()
  {
    var errors = Errors(Validation.Replace("\"can't be blank\"", "1 + \"x\"") + """
      struct A { @NotBlank a: string }
      struct B { @NotBlank b: string }
      A(a: "") >> check >> print
      B(b: "") >> check >> print
      """);

    Assert.Single(errors, e => e == "expected int, found string");
  }

  [Fact]
  public void AReflectingBody_HasItsNamesForTheEditor()
  {
    var source = Validation + "struct S { @NotBlank s: string }\nS(s: \"x\") >> check >> print";
    var analysis = Pipeline.Analyze(source);
    var at = source.IndexOf("[] -> mut problems", StringComparison.Ordinal) + "[] -> mut ".Length;

    var problems = Assert.Single(analysis.Symbols, s => s.Span.Start.Index == at);
    Assert.Equal("problems", problems.Name);
    Assert.Equal("[Problem]", problems.Type);
  }

  private const string Routes = """
    use std.reflect
    struct Route { method: string = "GET", path: string }
    struct Secret {}
    @Route(path: "/users")
    fn list_users(query: string): string { "all users {query}" }
    @Route(method: "POST", path: "/users/new")
    fn add_user(@Secret token: string): string { "added with {token}" }
    fn handle(path: string, input: string): string {
      [list_users, add_user] >> for handler {
        reflect.attribute(handler, Route) -> route
        if path == route.path { return handler(input) }
      }
      "not found"
    }
    fn describe(): [string] {
      [list_users, add_user] >> for handler {
        reflect.attribute(handler, Route) -> route
        reflect.parameters(handler) >> for p {
          if p >> reflect.has(Secret) { "{p.name} (secret)" } else { "{p.name}: {reflect.name(p.type)}" }
        } -> names
        "{route.method} {route.path} {reflect.name(handler)}"
      }
    }

    """;

  [Fact]
  public void AFunctionsAttributesAndParameters_AreRead()
  {
    Assert.Equal("""
      all users ?q
      added with abc
      not found
      ["GET /users list_users", "POST /users/new add_user"]
      [<fn handle>]

      """, Run(Routes + """
      "/users" >> handle("?q") >> print
      "/users/new" >> handle("abc") >> print
      "/x" >> handle("") >> print
      describe() >> print
      [handle] >> print
      """));
  }

  [Fact]
  public void AnEnumsCases_AreRead()
  {
    Assert.Equal("[\"tiny\", \"Medium\", \"huge\"]\n", Run("""
      use std.reflect
      struct Label { text: string }
      enum Size { @Label(text: "tiny") Small, Medium, @Label(text: "huge") Large }
      fn labels[T](_value: T): [string] {
        reflect.cases(T) >> for c {
          if c >> reflect.attribute(Label) -> label { label.text } else { c.name }
        }
      }
      Small >> labels >> print
      """));
  }

  [Fact]
  public void BreakAndContinue_LeaveAnUnrolledLoop()
  {
    Assert.Equal("""
      a
      c
      ["a", "c"]
      a
      ["a", "b"]
      [1, 2, 3]

      """, Run("""
      use std.reflect
      struct Skip {}
      struct Stop {}
      fn names[T](value: T): [string] {
        reflect.fields(T) >> for field {
          if field >> reflect.has(Skip) { continue }
          field.name >> print
          field.name
        }
      }
      fn until[T](value: T): [string] {
        reflect.fields(T) >> for field {
          if field >> reflect.has(Stop) { break }
          field.name >> print
        }
        reflect.fields(T) >> for field {
          if field.name == "b" { break field.name }
          field.name
        }
      }
      fn runtime[T](value: T): [int] {
        reflect.fields(T) >> for field {
          value >> reflect.get(field) -> v
          if v > 3 { continue }
          v
        }
      }
      struct P { a: int, @Skip b: int, c: int }
      struct Q { a: int, @Stop b: int, c: int }
      P(a: 1, b: 2, c: 3) >> names >> print
      Q(a: 1, b: 2, c: 3) >> until >> print
      P(a: 1, b: 2, c: 3) >> runtime >> print
      """));
  }

  // Top-level code that reflects is worked out in its own place, as a
  // function that reflects is: a loop over fields unrolled, an attribute's
  // test decided, a comptime value beside it.
  [Fact]
  public void TopLevelCode_CanReflect()
  {
    Assert.Equal("User\nname, age\nname = Ada\nage = 36\n[\"Dot\", \"Circle\"]\nname must not be blank\n[\"name 42\", \"age 42\"]\n", Run("""
      use std.reflect
      use std.strings
      struct NotBlank {}
      struct User { @NotBlank name: string, age: int = 0 }
      enum Shape { Dot, Circle(radius: int) }
      fn double(n: int): int { n * 2 }
      reflect.name(User) >> print
      reflect.fields(User) >> for field { field.name } -> names
      names >> strings.join(", ") >> print
      User(name: "Ada", age: 36) -> ada
      reflect.fields(User) >> for field {
        "{field.name} = {ada >> reflect.get(field)}" >> print
      }
      reflect.cases(Shape) >> for c { c.name } >> print
      reflect.fields(User) >> for field {
        if field >> reflect.has(NotBlank) { "{field.name} must not be blank" >> print }
      }
      comptime double(21) -> answer
      reflect.fields(User) >> for field { "{field.name} {answer}" } >> print
      """));
  }

  // The editor still sees top-level code that reflects as written.
  [Fact]
  public void TopLevelCodeThatReflects_KeepsItsPlacesForTheEditor()
  {
    const string source = """
      use std.reflect
      struct User { name: string }
      User(name: "Ada") -> ada
      reflect.fields(User) >> for field { ada >> reflect.get(field) >> print }
      """;

    var analysis = Pipeline.Analyze(source);
    var uses = analysis.Symbols.Where(s => s.Name == "ada").ToList();
    Assert.True(uses.Count >= 2, string.Join(", ", uses.Select(u => u.Span)));
    Assert.All(uses, u => Assert.False(u.Span.Start.Derived != 0));
  }

  [Theory]
  [InlineData("fn f[T](v: T) { reflect.fields(T) >> for field { field >> print } }\nstruct P { x: int }\nP(x: 1) >> f",
    "a field from std.reflect.fields only exists while compiling: read its name, or the field with std.reflect.get")]
  [InlineData("fn f[T](v: T) { reflect.fields(T) >> for field { } }\n5 >> f", "std.reflect.fields takes a struct, found int")]
  [InlineData("fn f[T](v: T) { reflect.fields(T) >> for field { } }\nfn g[U](u: U) { u >> f }\nstruct P { x: int }\nP(x: 1) >> g",
    "'f' reads its type while compiling, so it needs a known type here, not U")]
  [InlineData("reflect.name(5) >> print", "std.reflect.name needs values known while compiling here")]
  [InlineData("fn f[T](v: T): [string] { reflect.cases(T) >> for c { c.name } }\n5 >> f", "std.reflect.cases takes an enum, found int")]
  [InlineData("enum E { A }\nfn f[T](v: T): [string] { reflect.cases(T) >> for c { c } }\nA >> f",
    "a case from std.reflect.cases only exists while compiling: read its name or attributes")]
  public void AWrongUse_IsReported(string body, string message)
  {
    Assert.Contains(message, Errors("use std.reflect\n" + body));
  }
}
