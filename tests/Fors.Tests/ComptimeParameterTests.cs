using Fors.Syntax;

namespace Fors.Tests;

// `comptime handler: F`: a function is copied for each call with the values
// given to its comptime parameters (a literal or a function's name), which
// its body reads while compiling, as it reads its type parameters; a
// function given is still called through the parameter. A copy can stop
// compiling with std.reflect.compile_error, reported at the call.
public sealed class ComptimeParameterTests : IDisposable
{
  private readonly string _folder = Directory.CreateTempSubdirectory("fors-comptime-params-").FullName;

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  private static string Run(string source, string? path = null)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output, path: path);
    Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.Span.Start.Line}:{e.Span.Start.Column} {e.MessageWithHint}")));
    return output.ToString();
  }

  private static IReadOnlyList<Diagnostic> Errors(string source, string? path = null) =>
    Pipeline.Compile(source, path: path).Diagnostics;

  [Fact]
  public void AComptimeParameter_ParsesAsWritten()
  {
    Assert.Equal("(fn f [F] ((comptime handler F) (n int)) string (block \"\"))",
      Printer.Print(Pipeline.Parse("fn f[F](comptime handler: F, n: int): string { \"\" }").Program));
  }

  [Fact]
  public void AFunctionGiven_IsReadWhileCompiling_AndCalled()
  {
    Assert.Equal("""
      get_user(id: int, name: string) gives user 1 a
      health() gives ok

      """, Run("""
      use std.reflect
      fn describe[F](comptime handler: F): string {
        reflect.parameters(handler) >> for p { "{p.name}: {reflect.name(p.type)}" } -> parts
        "{reflect.name(handler)}({parts >> std.strings.join(", ")})"
      }
      fn get_user(id: int, name: string): string { "user {id} {name}" }
      fn health(): string { "ok" }
      "{describe(get_user)} gives {get_user(1, "a")}" >> print
      "{describe(health)} gives {health()}" >> print
      """));
  }

  [Fact]
  public void APlainValue_DecidesItsCopysIfs_AndIsPassedOn()
  {
    Assert.Equal("health check: health\n/users/:id -> get_user\nfive is 4\n", Run("""
      use std.reflect
      fn name_of[F](comptime handler: F): string { reflect.name(handler) }
      fn route[F](comptime pattern: string, comptime handler: F): string {
        if pattern == "/health" { "health check: " ++ name_of(handler) } else { pattern ++ " -> " ++ name_of(handler) }
      }
      fn get_user(id: int): string { "u" }
      fn health(): string { "ok" }
      route("/health", health) >> print
      route("/users/:id", get_user) >> print
      fn length_of(comptime text: string): string { "{text} is {text >> length}" }
      length_of("five") >> print
      """));
  }

  [Fact]
  public void EachValue_GetsACopyOfItsOwn_AndTheSameValueSharesOne()
  {
    Assert.Equal("1\na\n1\n[1, 2]\ntrue\n", Run("""
      fn f[T](comptime x: T): string { "{x}" }
      f(1) >> print
      f("a") >> print
      f(1) >> print
      f([1, 2]) >> print
      f(true) >> print
      """));
  }

  [Fact]
  public void AModule_MakesTheCopy_CallingAFunctionItCantName()
  {
    File.WriteAllText(Path.Combine(_folder, "lib.fors"), """
      use std.reflect
      pub fn wrap[F](comptime name: string, comptime handler: F): fn(int): string {
        reflect.parameters(handler) >> length -> count
        fn(n) { "{name}/{count}: " ++ handler(n) }
      }
      """);
    var main = Path.Combine(_folder, "main.fors");
    const string source = """
      use lib
      fn double(n: int): string { "{n * 2}" }
      fn shout(n: int): string { "{n}!" }
      lib.wrap("d", double) -> a
      lib.wrap("s", shout) -> b
      a(4) >> print
      b(4) >> print
      """;
    File.WriteAllText(main, source);
    Assert.Equal("d/1: 8\ns/1: 4!\n", Run(source, main));
  }

  [Fact]
  public void CompileError_IsReportedAtTheCall()
  {
    var errors = Errors("""
      use std.reflect
      fn route[F](comptime wanted: string, comptime handler: F): string {
        reflect.parameters(handler) >> for p { p.name } -> names
        if !(names >> has(wanted)) { reflect.compile_error("the handler has no parameter '{wanted}'") }
        "{wanted} ok"
      }
      fn get_user(id: int): string { "u{id}" }
      route("id", get_user) >> print
      route("idd", get_user) >> print
      """);
    var error = Assert.Single(errors);
    Assert.Equal("the handler has no parameter 'idd'", error.Message);
    Assert.Equal(9, error.Span.Start.Line);
    Assert.Equal(4, Assert.Single(error.RelatedLabels).Span.Start.Line);
  }

  [Theory]
  [InlineData("fn f[T](comptime x: T): T { x }\n5 -> y\nf(y) >> print",
    "'x' is a comptime parameter of 'f', so it needs a value known while compiling")]
  [InlineData("fn outer(): int {\n  fn inner(comptime q: int): int { q }\n  inner(1)\n}\nouter() >> print",
    "only a top-level function's parameter can be comptime")]
  [InlineData("fn(comptime z: int) { z } -> h", "only a declared function's parameter can be comptime")]
  public void AWrongComptimeParameter_IsReported(string source, string message)
  {
    Assert.Contains(Errors(source), d => d.Message == message);
  }

  // std.reflect.call writes the body out for each parameter, typed for
  // it, and std.reflect.returns gives what the function gives; plain
  // values bound in a copy, comparisons, text functions, `if`s, `get` and
  // `first` are worked out while compiling, so the copy keeps one branch.
  [Fact]
  public void Call_BindsEachParameterByItsType()
  {
    Assert.Equal("db 5 / page 2 / string\n", Run("""
      use std.reflect
      use std.strings
      struct Db { n: int = 5 }
      struct Services { db: Db }
      fn bind[S, F](services: S, comptime pattern: string, comptime h: F): string {
        reflect.call(h, fn(p) {
          reflect.name(p.type) -> type_name
          reflect.fields(S) >> for f { if reflect.name(f.type) == type_name { f } } -> found
          if found >> length > 0 {
            services >> reflect.get(found >> std.lists.first)
          } else "{pattern}/" >> strings.contains(":{p.name}/") {
            2
          } else {
            "x"
          }
        }) -> result
        "{result} / {reflect.name(reflect.returns(h))}"
      }
      fn one(db: Db, page: int): string { "db {db.n} / page {page}" }
      bind(Services(db: Db()), "/items/:page", one) >> print
      """));
  }

  [Fact]
  public void AnErrorRaisedInACopyACopyAskedFor_LandsOnTheProgramsCall()
  {
    var errors = Errors("""
      use std.reflect
      fn check[F](comptime wanted: string, comptime h: F) {
        if !(reflect.parameters(h) >> for p { p.name } >> has(wanted)) { reflect.compile_error("no '{wanted}'") }
      }
      fn route[F](comptime wanted: string, comptime h: F): string {
        check(wanted, h)
        wanted
      }
      fn one(id: int): string { "{id}" }
      route("idd", one) >> print
      """);
    var error = Assert.Single(errors);
    Assert.Equal("no 'idd'", error.Message);
    Assert.Equal((10, 1), (error.Span.Start.Line, error.Span.Start.Column));
  }

  // std.reflect.implements asks whether a type has a trait (derived,
  // written, conditional, or given by the language), and
  // std.reflect.arguments gives a type's type arguments.
  [Fact]
  public void Implements_AndArguments_AreKnownWhileCompiling()
  {
    Assert.Equal("""
      true true false false
      false false false false
      false false true false
      false true true true
      false true false false
      User / ApiError

      """, Run("""
      use std.reflect
      use std.json
      trait Show { fn show(x: Self): string }
      struct A: json.Jsonable { n: int }
      struct B { n: int }
      struct C: Ordered { n: int }
      impl Show for A { fn show(_a: A): string { "A" } }
      fn check[T](_x: T): string {
        "{reflect.implements(T, Show)} {reflect.implements(T, json.Jsonable)} {reflect.implements(T, Ordered)} {reflect.implements(T, Number)}"
      }
      check(A(n: 1)) >> print
      check(B(n: 1)) >> print
      check(C(n: 1)) >> print
      check(5) >> print
      check([A(n: 1)]) >> print
      struct User { n: int }
      enum ApiError { Gone }
      fn parts[T](_x: T): string {
        reflect.arguments(T) -> types
        "{reflect.name(types >> std.lists.first)} / {reflect.name(types >> last)}"
      }
      fn give(): Result[User, ApiError] { Err(Gone) }
      give() >> parts >> print
      """));
  }

  [Fact]
  public void AKeywordWhereANameGoes_SaysSo()
  {
    Assert.Contains(Errors("fn f(trait: int): int { 1 }"),
      d => d.Message == "expected a parameter name ('trait' is a keyword, so it can't be a name)");
  }

  // `comptime t: type`: a copy per type given, a struct's name, a type
  // parameter or a field's type found by reflection, so a function can call
  // itself for each field's type; the parameter and its argument only exist
  // while compiling.
  [Fact]
  public void AType_GoesToAComptimeParameter_AndARecursionWalksFieldTypes()
  {
    Assert.Equal("""
      Line {from: Point {x: int, y: int}, label: string}
      Point {x: int, y: int}
      Line {from: Point {x: int, y: int}, label: string}

      """, Run("""
      use std.reflect
      use std.strings

      fn describe(comptime t: type): string {
        if reflect.kind(t) == "struct" {
          reflect.fields(t) >> for f { "{f.name}: {describe(f.type)}" } -> parts
          "{reflect.name(t)} \{{parts >> strings.join(", ")}}"
        } else {
          reflect.name(t)
        }
      }

      fn of[T](_value: T): string { describe(T) }

      struct Point { x: int, y: int }
      struct Line { from: Point, label: string }
      describe(Line) >> print
      describe(Point) >> print
      Line(from: Point(x: 0, y: 0), label: "a") >> of >> print
      """));
  }

  // A list given to a comptime parameter is known in the copy, `++` too, so
  // a walk can carry the types it is inside and stop at one holding itself.
  [Fact]
  public void AListOfTypesSeen_EndsAWalkOverATypeHoldingItself()
  {
    Assert.Equal("[\"Node\", \"Tree\"]\n", Run("""
      use std.reflect
      fn named(comptime t: type, comptime seen: [string]): [string] {
        reflect.name(t) -> name
        if seen >> has(name) {
          []
        } else reflect.kind(t) == "struct" {
          reflect.fields(t) >> for f { named(f.type, seen ++ [name]) } >> std.lists.flatten -> inner
          [name] ++ inner
        } else {
          reflect.arguments(t) >> for a { named(a, seen ++ [name]) } >> std.lists.flatten
        }
      }
      struct Node { value: int, next: Node? = none, tree: Tree? = none }
      struct Tree { root: Node }
      named(Node, []) >> std.lists.unique >> print
      """));
  }

  [Fact]
  public void AModule_TakesAType()
  {
    File.WriteAllText(Path.Combine(_folder, "lib.fors"), """
      use std.reflect
      pub fn names(comptime t: type): [string] { reflect.fields(t) >> for f { f.name } }
      """);
    var main = Path.Combine(_folder, "main.fors");
    const string source = """
      use lib
      struct P { a: int, b: string }
      lib.names(P) >> print
      """;
    File.WriteAllText(main, source);
    Assert.Equal("[\"a\", \"b\"]\n", Run(source, main));
  }

  [Theory]
  [InlineData("use std.reflect\nfn n(comptime t: type): string { reflect.name(t) }\nn(5) >> print",
    "'t' takes a type, such as a struct's name or a field's type")]
  [InlineData("5 -> x: type\nx >> print", "unknown type 'type'")]
  public void AWrongType_IsReported(string source, string message)
  {
    Assert.Contains(Errors(source), d => d.Message == message);
  }

  // The shape of a fluent validation library: a field named by text,
  // checked while compiling, with a getter of its own type.
  private const string Fields = """
    use std.reflect
    struct Field[T, U] { name: string, get: fn(T): U }
    fn field[T, U](comptime t: type, comptime name: string): Field[T, U] {
      reflect.fields(t) >> for f {
        if f.name == name { return Field(name: name, get: fn(v: T): U { v >> reflect.get(f) }) }
      }
      reflect.compile_error("{reflect.name(t)} has no field '{name}'")
    }
    fn longer[T](f: Field[T, string], than: int): fn(T): bool { fn(v: T): bool { (v >> f.get >> length) > than } }
    struct User { name: string, age: int }

    """;

  [Fact]
  public void WhatFollowsAReturnWorkedOutWhileCompiling_IsLeftOut()
  {
    Assert.Equal("Ada 36\ntrue\n", Run(Fields + """
      fn show(u: User): string {
        field(User, "name") -> n: Field[User, string]
        field(User, "age") -> a: Field[User, int]
        "{u >> n.get} {u >> a.get}"
      }
      User(name: "Ada", age: 36) >> show >> print
      fn check(u: User): bool { longer(field(User, "name"), 2)(u) }
      User(name: "Ada", age: 36) >> check >> print
      """));
  }

  [Fact]
  public void ACompileErrorAfterTheLoop_IsRaisedWhenNothingReturned()
  {
    var error = Assert.Single(Errors(Fields + """
      fn f(u: User): string { field(User, "nmae") -> n: Field[User, string]
        u >> n.get }
      """));
    Assert.Equal("User has no field 'nmae'", error.Message);
    Assert.Equal(11, error.Span.Start.Line);
  }

  [Fact]
  public void AMistakeInACopy_IsReportedAtTheCallThatAskedForIt()
  {
    var error = Assert.Single(Errors(Fields + """
      fn f(u: User): bool { longer(field(User, "age"), 2)(u) }
      """));
    Assert.Equal("expected string, found int", error.Message);
    Assert.Equal(11, error.Span.Start.Line);
    Assert.Contains(error.RelatedLabels, l => l.Text == "in 'field', for this call" && l.Span.Start.Line == 5);
  }

  [Fact]
  public void AMistakeOfTheFunctionsOwn_IsReportedOnceInIt()
  {
    var errors = Errors("""
      use std.reflect
      fn names(comptime t: type): int { reflect.fields(t) >> for f { f.name } -> all
        "x" + 1 }
      struct P { x: int }
      fn g(): int { names(P) }
      """);
    var error = Assert.Single(errors);
    Assert.Equal(3, error.Span.Start.Line);
  }

  // A type given to `comptime t: type` is `t` in the function's types, and
  // a `_` in its return type is what each copy's body gives.
  private const string Getters = """
    use std.reflect
    struct Getter[T, U] { name: string, get: fn(T): U? }
    fn start(comptime t: type): Getter[t, none] { Getter(name: "", get: fn(_v: t): none? { none }) }
    fn field[T, X](_from: Getter[T, X], comptime name: string): Getter[T, _] {
      reflect.fields(T) >> for f {
        if f.name == name { return Getter(name: name, get: fn(v: T) { v >> reflect.get(f) }) }
      }
      reflect.compile_error("{reflect.name(T)} has no field '{name}'")
    }
    fn size[T, U](v: T, g: Getter[T, [U]]): int { (v >> g.get ?? []) >> length }
    fn shout[T](v: T, g: Getter[T, string]): string { (v >> g.get ?? "") ++ "!" }
    struct User { name: string, tags: [string] = [], nick: string? = none }

    """;

  [Fact]
  public void ATypeGiven_IsATypeInTheSignature_AndAnUnderscoreIsWhatTheCopyGives()
  {
    Assert.Equal("2\nAda!\nnone\n", Run(Getters + """
      User(name: "Ada", tags: ["a", "b"]) >> size(start(User) >> field("tags")) >> print
      User(name: "Ada") >> shout(start(User) >> field("name")) >> print
      start(User) >> field("nick") -> nick
      User(name: "Ada") >> nick.get >> print
      """));
  }

  [Fact]
  public void AGetterFromAModule_HasItsFieldsType()
  {
    File.WriteAllText(Path.Combine(_folder, "getters.fors"), Getters.Replace("fn start", "pub fn start")
      .Replace("fn field", "pub fn field").Replace("struct Getter", "pub struct Getter").Replace("struct User", "struct Unused"));
    var main = Path.Combine(_folder, "main.fors");
    const string source = """
      use getters
      struct Item { title: string, count: int }
      getters.start(Item) >> getters.field("count") -> count
      Item(title: "x", count: 3) >> count.get ?? 0 >> then n { n + 1 } >> print
      """;
    File.WriteAllText(main, source);
    Assert.Equal("4\n", Run(source, main));
  }

  [Fact]
  public void AStageThatDoesntFitWhatIsPiped_IsUnderlined_NotTheChainBeforeIt()
  {
    var source = Getters + """
      fn as_text[T](g: Getter[T, string]): Getter[T, string] { g }
      fn f(): Getter[User, string] {
        start(User)
          >> field("tags")
          >> as_text
      }
      """;
    var error = Assert.Single(Errors(source), d => d.Message.StartsWith("expected"));
    Assert.Equal("expected Getter[User, string], found Getter[User, [string]]", error.Message);
    Assert.Equal(source.Split('\n').ToList().FindIndex(l => l.Contains(">> as_text")) + 1, error.Span.Start.Line);
  }

  [Fact]
  public void AnUnderscore_InAnOrdinaryFunctionsReturnType_IsReported()
  {
    var error = Assert.Single(Errors("fn f(x: int): [_] { [x] }"));
    Assert.StartsWith("'_' in a return type is worked out by each copy", error.Message);
  }

  [Fact]
  public void ATraitCallOnAGivenType_IsResolvedInEachCopy()
  {
    Assert.Equal("0\n0.0\n", Run("""
      fn zero_of(comptime t: type): t {
        zero() -> z: t
        z
      }
      zero_of(int) >> print
      zero_of(float) >> print
      """));
  }

  [Fact]
  public void AReturnOrAQuestionMark_InReflectMakesFunction_LeavesTheFunctionAroundIt()
  {
    Assert.Equal("Ok(P(a: 1, b: 2))\nErr(\"no b\")\nErr(\"can't convert \\\"x\\\" to int\")\n", Run("""
      use std.reflect
      struct P { a: int, b: int }
      fn parse(comptime t: type, text: [string: string]): Result[t, string] {
        Ok(reflect.make(t, fn(f) { (text >> get(f.name) ?? return Err("no {f.name}")) >> parse_int? }))
      }
      parse(P, ["a": "1", "b": "2"]) >> print
      parse(P, ["a": "1"]) >> print
      parse(P, ["a": "x", "b": "2"]) >> print
      """));
  }

  [Fact]
  public void ListsOfKnownLists_AreKnownWhileCompiling()
  {
    var errors = Errors("""
      use std.reflect
      struct Q { a: int, b: int }
      fn names[F](comptime handler: F) {
        reflect.parameters(handler) >> for p {
          if reflect.kind(p.type) == "struct" { reflect.fields(p.type) >> for f { f.name } } else { [p.name] }
        } >> std.lists.flatten -> all
        if !(all >> has("a") && all >> has("x")) { reflect.compile_error("missing") }
        if all >> has("q") { reflect.compile_error("q isn't a name") }
        if all >> length != 3 { reflect.compile_error("three names") }
      }
      fn h(x: int, q: Q): int { x }
      fn go() { names(h) }
      """);
    Assert.Empty(errors);
  }

  [Fact]
  public void AMapInAnAttribute_IsKnownWhileCompiling_AndWrittenBack()
  {
    Assert.Equal("[\"a\": \"first\", \"b\": \"second\"]\n[:]\n", Run("""
      use std.reflect
      struct Notes { said: [string: string] = [:] }
      @Notes(said: ["b": "second", "a": "first"])
      fn noted(): int { 1 }
      fn plain(): int { 2 }
      fn notes_of[F](comptime f: F): [string: string] {
        reflect.attribute(f, Notes) ?? Notes() -> notes
        notes.said
      }
      notes_of(noted) >> print
      notes_of(plain) >> print
      """));
  }
}
