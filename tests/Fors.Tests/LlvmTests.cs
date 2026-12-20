using System.Diagnostics;
using System.Text.RegularExpressions;
using Fors.Cli;
using Fors.Llvm;

namespace Fors.Tests;

// The native backend: `fors build` writes a program as LLVM IR and
// links it with the Rust runtime (runtime/). The IR is checked here as text;
// the programs are also built and run, and must print what the VM prints,
// when clang, cargo and the runtime's functions are all there (the tests
// return early otherwise).
public sealed class LlvmTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-llvm-{Guid.NewGuid():N}");

  public LlvmTests()
  {
    Directory.CreateDirectory(_folder);
  }

  public void Dispose()
  {
    Directory.Delete(_folder, recursive: true);
  }

  private static string Text(string source, Span span) => source[span.Start.Index..span.End.Index];

  // Writing the IR

  [Fact]
  public void AFunction_IsAnLlvmFunction()
  {
    var result = Pipeline.EmitLlvm("fn fib(n: int): int { if n < 2 { n } else { fib(n - 1) + fib(n - 2) } }\n"
                                   + "30 >> fib >> print", "fib.fors");

    Assert.Empty(result.Diagnostics);
    Assert.Contains("define internal i64 @fn.fib(i64 %p.n)", result.Text);
    Assert.Contains("define i32 @main(i32 %argc, ptr %argv)", result.Text);
    Assert.Contains("call void @fors_set_file(", result.Text);
    Assert.Contains("@llvm.ssub.with.overflow.i64", result.Text);
    Assert.Contains("call void @fors_print_int(", result.Text);
    Assert.Contains("c\"fib.fors\"", result.Text);
  }

  [Theory]
  [InlineData("fn(a: unknown): unknown { a }(1) >> print",
    "the native backend doesn't support calling a fn(unknown): unknown yet", "fn(a: unknown): unknown { a }(1)")]
  public void WhatIsntSupported_IsAnErrorWhereItIs(string source, string message, string covered)
  {
    var error = Pipeline.EmitLlvm(source, "x.fors").Diagnostics.First();

    Assert.Equal(message, error.Message);
    Assert.Equal(covered, Text(source, error.Span));
  }

  // Text

  private static string Ir(string source)
  {
    var result = Pipeline.EmitLlvm(source, "x.fors");
    Assert.Empty(result.Diagnostics);
    return result.Text;
  }

  // The same program gives the same IR each time, even in one process
  // (`fors run --watch`): the code comptime calls work out is numbered by
  // the checker, not the process, and the numbers reach the names of the
  // functions compiled from it, which a build's cached parts are found by.
  [Fact]
  public void TheSameProgram_GivesTheSameIr_EachTime()
  {
    const string source = "use std.json\nuse std.reflect\nstruct P: json.Jsonable { a: int, b: [string] }\n"
                          + "fn names[T](value: T): [string] { std.reflect.fields(T) >> for f { std.reflect.name(f) } }\n"
                          + "P(a: 1, b: []) >> names >> print\nP(a: 1, b: [\"x\"]) >> json.encode >> print\n";
    Assert.Equal(Ir(source), Ir(source));
  }

  // A call in tail position to a function of the same parameter types is a
  // musttail call, the function's values released before it; one to a
  // function of other parameter types is a plain tail call, and one whose
  // value is used further isn't one.
  [Fact]
  public void ACallInTailPosition_IsATailCall()
  {
    var ir = Ir("""
      fn f(n: int): int { if n == 0 { 0 } else { f(n - 1) } }
      fn g(n: int, m: int): int { f(n + m) }
      fn h(n: int): int { f(n) + 1 }
      [f(1), g(1, 2), h(3)] >> print
      """);
    Assert.Contains("musttail call i64 @fn.f(i64", ir);
    Assert.Matches(@"= tail call i64 @fn\.f\(i64 [^\n]*\n\s*ret i64", ir);
    Assert.Single(System.Text.RegularExpressions.Regex.Matches(ir, "musttail"));
  }

  // A built-in owns the list it is given, so push takes it over: it grows in
  // place when nothing else holds it, as in `items >> push(x) -> more`,
  // which copied the list on every push before (quadratic natively).
  [Fact]
  public void APush_TakesTheListOver()
  {
    var ir = Ir("fn grow(xs: [int], n: int): [int] { if n == 0 { xs } else { xs >> push(n) -> more\n grow(more, n - 1) } }\n"
                + "grow([], 3) >> print");
    Assert.Contains("@fors_list_push_owned(", ir);
    Assert.DoesNotContain("call ptr @fors_list_push(", ir);
  }

  // A read of a variable that a later statement of its block assigns again
  // hands the value over, even inside a loop, so a map kept in a mut
  // variable is changed in place: popped, changed and set back. A jump
  // between the read and the assignment could leave the variable empty
  // while it is still used (the next round reads it), so then the read
  // retains.
  [Theory]
  [InlineData("", 2)]
  [InlineData("if i == 3 { break }\n", 1)]
  [InlineData("if i == 3 {\n  i + 1 => i\n  continue\n}\n", 1)]
  public void AReadTheBlockOverwritesLater_HandsTheValueOver(string between, int handedOver)
  {
    var ir = Ir($$"""
      use std.maps
      fn run(n: int): int {
        ["k": [0]] -> mut state
        0 -> mut i
        while i < n {
          state >> maps.pop("k") -> (found, rest)
          {{between}}rest >> set("k", (found ?? []) ++ [i]) => state
          i + 1 => i
        }
        state >> get("k") ?>> length ?? 0
      }
      run(5) >> print
      """);
    var body = ir.Split("\ndefine ").Single(f => f.Split('\n')[0].Contains("@fn.run("));
    Assert.Equal(handedOver, body.Split('\n').Count(line => line.Contains("store ptr null, ptr %v.state.")));
  }

  // A read inside code that leaves the function (a return's value, or a
  // block ending in return) is the last one even though another read
  // follows it in the text, so both hand the list over instead of retaining
  // it; even in a loop, since the return leaves the loop too. A read that a
  // loop inside the return's value repeats still retains.
  [Fact]
  public void AReadBeforeAReturn_HandsTheValueOver()
  {
    static string Body(string ir, string name) =>
      ir.Split("\ndefine ").Single(f => f.Split('\n')[0].Contains($"@fn.{name}("));

    var ir = Ir("""
      fn grow(xs: [int], n: int): [int] {
        if n > 100 { return xs >> push(0) }
        xs >> push(n)
      }
      fn seek(xs: [int], n: int): [int] {
        0 -> mut i
        while i < n {
          if i == 50 {
            xs >> push(i) -> more
            return more
          }
          i + 1 => i
        }
        xs
      }
      fn each(xs: [int], ys: [int]): [[int]] {
        if ys == [] { return [] }
        return ys >> for y { xs >> push(y) }
      }
      grow([1], 3) >> print
      seek([1], 60) >> print
      each([1], [2, 3]) >> print
      """);

    Assert.DoesNotContain("fors_list_retain", Body(ir, "grow"));
    Assert.DoesNotContain("fors_list_retain", Body(ir, "seek"));
    Assert.Contains("fors_list_retain", Body(ir, "each"));
  }

  // The constant a text literal is.
  private static string Text(string ir, string text) =>
    Regex.Match(ir, $@"(@text\.\w+) = private unnamed_addr constant .* c""{Regex.Escape(text)}""").Groups[1].Value;

  [Fact]
  public void ALiteral_IsAConstantWithTheHeaderOfAnyText()
  {
    var ir = Ir("\"hello\" >> print\n\"hello\" >> print");

    var hello = Text(ir, "hello");
    Assert.Contains($"{hello} = private unnamed_addr constant {{ i64, i64, [5 x i8] }} "
                    + "{ i64 -1, i64 5, [5 x i8] c\"hello\" }, align 8", ir);
    Assert.Single(Regex.Matches(ir, @"@text\.\w+ = "));
    Assert.Equal(2, ir.Split($"call void @fors_print_text(ptr {hello})").Length - 1);
  }

  [Fact]
  public void ALiteralsLength_CountsItsUtf8Bytes()
  {
    Assert.Contains("{ i64 -1, i64 7, [7 x i8] c\"\\C3\\A9 \\F0\\9F\\91\\8B\" }", Ir("\"é 👋\" >> print"));
    Assert.Contains("{ i64 -1, i64 3, [3 x i8] c\"a\\0Ab\" }", Ir("\"a\\nb\" >> print"));
    Assert.Contains("{ i64 -1, i64 0, [0 x i8] c\"\" }", Ir("\"\" >> print"));
  }

  [Fact]
  public void Joining_CallsTheRuntime()
  {
    var ir = Ir("\"a\" ++ \"b\" >> print");
    Assert.Contains($"call ptr @fors_text_append_owned(ptr {Text(ir, "a")}, ptr {Text(ir, "b")})", ir);
  }

  [Fact]
  public void Interpolation_WritesEachPartIntoOneBuilder()
  {
    var ir = Ir("1 -> n\n\"n is {n}, {n > 0}\" >> print");

    Assert.Single(ir.Split("define internal i32 @fors.main")[1].Split("call ptr @fors_builder_new()").Skip(1));
    Assert.Contains("call void @fors_write_int(ptr", ir);
    Assert.Contains("call void @fors_write_bool(ptr", ir);
    Assert.Contains("call ptr @fors_builder_finish(ptr", ir);
    Assert.DoesNotContain("call ptr @fors_text_concat(", ir);
  }

  [Fact]
  public void StringOfAValue_WritesIt_AndOfTextIsTheTextItself()
  {
    Assert.Matches(@"call void @fors_write_int\(ptr %t\d+, i64 5\)", Ir("5 >> string >> print"));
    Assert.DoesNotContain("@fors_builder_new", Ir("\"a\" >> string >> print").Split("define internal i32 @fors.main")[1]);
  }

  [Fact]
  public void EqualityAndLength_CallTheRuntime()
  {
    var ir = Ir("(\"a\" == \"b\") >> print\n(\"a\" != \"b\") >> print\n\"abc\" >> length >> print");

    Assert.Equal(2, ir.Split($"call zeroext i1 @fors_text_equal(ptr {Text(ir, "a")}, ptr {Text(ir, "b")})").Length - 1);
    Assert.Contains($"call i64 @fors_text_length(ptr {Text(ir, "abc")})", ir);
  }

  [Fact]
  public void TextInFunctionsAndVariables_IsAPointer()
  {
    var ir = Ir("fn shout(s: string): string { s ++ \"!\" }\n\"hi\" -> mut t\nt >> shout => t\nt >> print");

    Assert.Contains("define internal ptr @fn.shout(ptr %p.s)", ir);
    Assert.Contains("@g.t = internal global ptr null", ir);
  }

  [Fact]
  public void AVariablesText_IsReleasedWhenItGoes_AndALiteralNever()
  {
    var ir = Ir("fn show(s: string) { s >> print }\n\"a\" ++ \"b\" -> x\nshow(x)\nx >> print");

    Assert.Contains("call void @fors_text_retain(", ir);
    Assert.Contains("call void @fors_text_release(", ir);
    Assert.DoesNotContain("@fors_text_release(ptr @text", ir);
    Assert.DoesNotContain("@fors_text_retain(ptr @text", ir);
    Assert.Contains("call void @fors_check_leaks()", ir);
  }

  // A retain and the release of the same value with only reading between
  // them change nothing, and are dropped; a call to the program's code
  // between them keeps them, since it could reassign a global holding it.
  [Fact]
  public void ARetainAndReleaseAroundOnlyReading_AreDropped()
  {
    var main = Ir("\"a\" ++ \"b\" -> x\n(x == \"ab\") >> print\nx >> length >> print")
      .Split("define internal i32 @fors.main")[1];
    var kept = Ir(KeptAcrossACall).Split("define internal i32 @fors.main")[1];
    // a struct's, released by its type's own function
    var field = Ir("struct Point { x: int, y: int }\nPoint(x: 1, y: 2) -> p\np.x >> print")
      .Split("define internal i32 @fors.main")[1];

    Assert.DoesNotContain("@fors_text_retain(", main);
    Assert.Contains("@fors_text_retain(", kept);
    Assert.DoesNotContain("@fors_object_retain(", field);
  }

  // g reassigns x while x's value is being compared: the retain keeps it
  // alive across the call.
  private const string KeptAcrossACall =
    "\"a\" ++ \"b\" -> mut x\nfn g(): string {\n  \"c\" ++ \"d\" => x\n  \"ab\"\n}\n(x == g()) >> print\nx >> print";

  [Fact]
  public void AValueAGlobalHeld_OutlivesTheGlobalBeingReassigned()
  {
    var path = Path.Combine(_folder, "kept.fors");
    var emitted = Pipeline.EmitLlvm(KeptAcrossACall, path);
    if (!ToolsAreThere(RuntimeFunctionsCalled(emitted.Text)))
    {
      return;
    }

    var ir = Path.Combine(_folder, "kept.ll");
    var executable = NativeBuild.ExecutableName(Path.Combine(_folder, "kept"));
    File.WriteAllText(ir, emitted.Text);
    Assert.True(NativeBuild.TryLink(ir, executable, out var error), error);

    Assert.Equal((0, "true\ncd\n", ""), Execute(executable));
  }

  // Lists

  [Fact]
  public void AListLiteral_IsMadeByTheRuntime_WithItsItemsWrittenInIt()
  {
    var ir = Ir("[5, 6] >> print");

    Assert.Contains("call ptr @fors_list_new(ptr @desc.", ir);
    Assert.Contains("getelementptr inbounds i64, ptr", ir);
    Assert.Contains("store i64 6, ptr", ir);
    Assert.Contains("call void @fors_list_write(", ir);
    Assert.Contains("call void @fors_list_release(", ir);
  }

  // A list's items are described to the runtime: their size, and the
  // functions retaining, releasing, comparing and writing one.
  [Theory]
  [InlineData("[true] >> print", "constant %desc { i64 1, ")]
  [InlineData("[\"a\"] >> print", "constant %desc { i64 8, ")]
  [InlineData("[(1, true)] >> print", "constant %desc { i64 16, ")]
  [InlineData("[1, none] >> print", "constant %desc { i64 16, ")]
  [InlineData("[] -> xs: [string]\nxs >> push(\"a\") >> print", "@fors_list_push(ptr")]
  public void ALists_Items_AreDescribedToTheRuntime(string source, string expected)
  {
    Assert.Contains(expected, Ir(source));
  }

  [Fact]
  public void ALength_AndAnItem_AreReadFromTheListItself()
  {
    var ir = Ir("[1, 2] -> xs\n(xs >> get(1) ?? 0) + (xs >> length) >> print");

    Assert.Contains("getelementptr inbounds %list, ptr", ir);
    Assert.Contains("i32 1", ir);
    Assert.Contains("phi i64", ir);
    Assert.DoesNotContain("@fors_list_length", ir);
  }

  [Fact]
  public void AProgramsOwnErrors_ComeFirst()
  {
    Assert.Equal("'y' is not defined", Assert.Single(Pipeline.EmitLlvm("y >> print", "x.fors").Diagnostics).Message);
  }

  // Building and running

  public static TheoryData<string> Programs => new()
  {
    // std.results: an error changed by a case as a function, and another try
    """
    use std.results
    enum AppError { Bad(string), Missing }
    fn read(t: string): Result[int, AppError] {
      t >> parse_int >> results.map_error(Bad)? -> n
      Ok(n + 1)
    }
    "x" >> read >> print
    "4" >> read >> print
    "y" >> parse_int >> results.or_else(fn(_e) { "8" >> parse_int }) >> print
    """,
    // one case of an enum brought in by a use list, made and matched
    """
    use std.http.{Get, Post}
    fn verb(m: std.http.Method): string {
      m >> match {
        Get { "get" }
        Post { "post" }
        _ { "other" }
      }
    }
    Get >> verb >> print
    Post >> verb >> print
    """,
    // `?` in top-level code, and expect on a Result: the value, or the
    // program stopped with the failure
    """
    "12" >> parse_int? -> n
    n + 1 >> print
    "7" >> parse_int >> expect("not a number") >> print
    [1, 2] >> get(1)? >> print
    "x" >> parse_int >> expect("not a number") >> print
    """,
    """
    "ok" >> print
    "x" >> parse_int? -> n
    n >> print
    """,
    // std.sqlite and std.time: times written as SQLite writes its own and
    // read back, a Timestamp also from a zone or seconds since 1970
    """
    use std.sqlite
    use std.time.{dates, durations, times, timestamps}
    struct Post {
      title: string
      at: timestamps.Timestamp
      day: dates.Date? = none
      clock: times.Time? = none
      took: durations.Duration? = none
    }
    fn go(): Result[none, sqlite.SqlError] {
      sqlite.memory()? -> db
      db >> sqlite.script("create table posts (title text, at text not null default current_timestamp, day text, clock text, took integer)")?
      timestamps.Timestamp(nanoseconds: 1765203000250000000) -> at
      dates.new(2026, 12, 8) >> expect("a date") -> day
      times.new(9, 30, 0) >> expect("a time") -> clock
      db >> sqlite.execute("insert into posts values (?, ?, ?, ?, ?)", ("a", at, day, clock, durations.seconds(3)))? -> _
      db >> sqlite.execute("insert into posts (title, at) values (?, ?)", ("b", "2026-12-08T11:00:00+01:00"))? -> _
      db >> sqlite.execute("insert into posts (title, at) values (?, ?)", ("c", 1765188000))? -> _
      db >> sqlite.rows("select at, day, clock, took from posts where title = 'a'", none)? >> print
      db >> sqlite.query("select * from posts order by title", none)? -> posts: [Post]
      posts >> for p { "{p.title} {p.at >> timestamps.format} {p.day} {p.clock} {p.took}" >> print }
      (posts >> get(0) ?? none) ?>> then p { p.at == at } >> print
      db >> sqlite.query("select count(*) from posts where title != 'c' and at < datetime('2026-01-01')", none)? -> early: [int]
      early >> print
      db >> sqlite.execute("insert into posts (title, at) values ('d', 'never')", none)? -> _
      db >> sqlite.query("select * from posts where title = 'd'", none) -> bad: Result[[Post], sqlite.SqlError]
      bad >> print
      Ok(none)
    }
    go() >> expect("failed")
    """,
    // std.sqlite: rows into structs and single columns, parameters as a
    // tuple with none as NULL, failures as kinds, and transactions that roll
    // back on an Err or a runtime error
    """
    use std.panics
    use std.sqlite
    struct User { id: int, @sqlite.Column(name: "user_name") name: string, email: string? = none, admin: bool = false }
    fn count(db: sqlite.Db): int {
      db >> sqlite.query("select count(*) from users", none) >> match {
        Ok(counts) { counts >> get(0) ?? -1 }
        Err(_) { -1 }
      }
    }
    fn go(): Result[none, sqlite.SqlError] {
      sqlite.memory()? -> db
      db >> sqlite.script("create table users (id integer primary key, user_name text not null unique, email text, admin integer not null default 0)")?
      db >> sqlite.execute("insert into users (user_name, email) values (?, ?)", ("Ada", "ada@example.com"))? >> print
      db >> sqlite.execute("insert into users (user_name, email) values (?, ?)", ("Grace", none))? -> _
      db >> sqlite.query("select * from users order by id", none)? -> users: [User]
      users >> print
      db >> sqlite.query_one("select user_name from users where id = ?", 2)? -> name: string?
      name >> print
      db >> sqlite.rows("select id from users order by id desc limit 1", none)? >> print
      db >> sqlite.execute("insert into users (user_name) values (?)", "Ada") >> print
      db >> sqlite.transaction(fn(db) {
        db >> sqlite.execute("insert into users (user_name) values (?)", "Edsger")?
        db >> sqlite.execute("insert into users (user_name) values (?)", "Ada")
      }) >> print
      db >> count >> print
      fn() {
        db >> sqlite.transaction(fn(db) {
          db >> sqlite.execute("insert into users (user_name) values (?)", "Barbara")?
          [1] >> get(5) >> expect("no fifth item") -> _
          Ok(1)
        }) -> _
      } >> panics.recover >> match {
        Ok(_) { "no error?" >> print }
        Err(p) { "rolled back after: {p.message}" >> print }
      }
      db >> count >> print
      db >> sqlite.close
      Ok(none)
    }
    go() >> print
    """,
    // std.panics.resume: clean up, then fail again at the same place
    """
    use std.panics
    fn guarded(work: fn(): int): int {
      work >> panics.recover >> match {
        Ok(value) { value }
        Err(panic) {
          "cleaning up after: {panic.message}" >> print
          panic >> panics.resume
        }
      }
    }
    fn divide(n: int): int { 10 / n }
    guarded(fn() { divide(2) }) >> print
    fn() { guarded(fn() { divide(0) }) } >> panics.recover >> match {
      Ok(_) { "no error?" >> print }
      Err(p) { "caught again: {p.message} at {p.line}:{p.column}" >> print }
    }
    """,
    // a comptime parameter taking a type, walking field types by recursion,
    // and a function with only plain comptime parameters
    """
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
    fn greet(comptime who: string): string { "hi {who}" }
    struct Point { x: int, y: int }
    struct Line { from: Point, label: string }
    describe(Line) >> print
    describe(int) >> print
    greet("ada") >> print
    """,
    // a value known while compiling whose type is written keeps it: an
    // empty list taken apart in a loop
    """
    use std.reflect
    trait Tagged { fn tag(x: Self): int }
    struct P { a: int }
    struct Q { b: int }
    impl Tagged for Q { fn tag(q: Q): int { q.b } }
    fn tagged(comptime t: type): [string] {
      if reflect.implements(t, Tagged) { [("x", 1)] } else { [] } -> pairs: [(string, int)]
      pairs >> for (name, n) { "{name}={n}" }
    }
    tagged(P) >> print
    tagged(Q) >> print
    """,
    // a type given to `comptime t: type` used as a type, and a `_` in a
    // return type worked out from each copy
    """
    use std.reflect
    struct Getter[T, U] { name: string, get: fn(T): U? }
    fn start(comptime t: type): Getter[t, none] { Getter(name: "", get: fn(_v: t): none? { none }) }
    fn field[T, X](_from: Getter[T, X], comptime name: string): Getter[T, _] {
      reflect.fields(T) >> for f {
        if f.name == name { return Getter(name: name, get: fn(v: T) { v >> reflect.get(f) }) }
      }
      reflect.compile_error("{reflect.name(T)} has no field '{name}'")
    }
    struct User { name: string, tags: [string] = [], nick: string? = none }
    start(User) >> field("tags") -> tags
    start(User) >> field("nick") -> nick
    User(name: "Ada", tags: ["a", "b"]) -> u
    (u >> tags.get ?? []) >> length >> print
    u >> nick.get >> print
    """,
    // a field found by name while compiling, returning from inside the
    // unrolled loop, with a compile_error after it for a name not there
    """
    use std.reflect
    struct Field[T, U] { name: string, get: fn(T): U }
    fn field[T, U](comptime t: type, comptime name: string): Field[T, U] {
      reflect.fields(t) >> for f {
        if f.name == name { return Field(name: name, get: fn(v: T): U { v >> reflect.get(f) }) }
      }
      reflect.compile_error("{reflect.name(t)} has no field '{name}'")
    }
    struct User { name: string, age: int }
    fn show(u: User): string {
      field(User, "name") -> n: Field[User, string]
      field(User, "age") -> a: Field[User, int]
      "{n.name}={u >> n.get} {a.name}={u >> a.get}"
    }
    User(name: "Ada", age: 36) >> show >> print
    """,
    // a list whose items nothing tells, joined with ++, takes the other side's items
    """
    struct T { name: string }
    fn f(): [T] {
      [none] >> for t { t ?? continue } -> a
      a ++ [T(name: "x")]
    }
    fn g(): [T] {
      [T(name: "y")] ++ ([none] >> for t { t ?? continue })
    }
    [f(), g(), f()] >> std.lists.flatten >> print
    [none] >> for t { t ?? continue } -> a
    a ++ [T(name: "z")] >> print
    """,
    // numbers in another base, and ranges where a list of ints is wanted
    """
    use std.lists
    use std.math
    [123 >> math.to_base(8), 255 >> math.to_base(16), -10 >> math.to_base(2), 0 >> math.to_base(36)] >> print
    -9223372036854775808 >> math.to_base(16) >> print
    ["ff", "FF", "-1010", "+z", "0xff", "", "8000000000000000"] >> lists.map(fn(t) { t >> math.parse_base(16) }) >> print
    0..6 >> lists.find(fn(k) { k * k > 10 }) >> print
    1..=10 >> lists.count(fn(n) { n % 3 == 0 }) >> print
    (1..=4) >> lists.map(fn(n) { "<{n}>" }) >> print
    1..=100 >> lists.sum >> print
    (5..1) >> lists.reverse >> print
    0..3 >> push(9) >> print
    fn total(xs: [int]): int { xs >> lists.sum }
    1..4 -> numbers
    [total(numbers), total(0..0)] >> print
    lists.zip(["a", "b"], 10..20) >> print
    0..4 >> for n { 0..=n >> lists.sum } >> print
    (0..5) >> length >> print
    """,
    // parameters written as tuples, taken apart as they come in
    """
    use std.lists
    use std.maps
    ["a": 3, "b": 1, "c": 2] >> maps.entries >> lists.sort_by(fn((_, count)) { -count }) >> print
    fn total((a, b): (int, int), (c, (d, _)): (int, (int, string))): int { a + b + c + d }
    total((1, 2), (3, (4, "x"))) >> print
    fn((x, y): (int, int)): int { x * y }((6, 7)) >> print
    [(1, "one"), (2, "two")] >> lists.map(fn((n, word)) { "{word}={n}" }) >> print
    fn swap[A, B]((a, b): (A, B)): (B, A) { (b, a) }
    swap(("left", [1, 2])) >> print
    fn count((n, acc): (int, [string])): [string] { if n == 0 { acc } else { count((n - 1, acc >> push("{n}"))) } }
    count((3, [])) >> print
    fn adders((a, _): (int, string)): [fn(int): int] { [fn(n) { n + a }, fn(n) { n * a }] }
    adders((10, "x")) >> lists.map(fn(f) { f(2) }) >> print
    """,
    // struct defaults that are values made of values, and raw strings
    """
    enum Color { Red, Rgb(r: int, g: int, b: int) }
    struct Counter { count: int = 0, step: int = 1 }
    struct Page {
      left: Counter = Counter(),
      right: Counter = Counter(step: 2),
      color: Color = Rgb(r: 1, g: 2, b: 3),
      pair: (int, Color?) = (1, none),
      list: [Color] = [Red],
      tags: [string: Counter] = ["a": Counter(count: 4)],
    }
    struct L { next: L? = L(next: none) }
    Page() >> print
    Page(left: Counter(count: 9)) >> print
    L() >> print
    r"C:\temp\{x}" >> print
    """,
    // maps and sets past one chunk (the runtime keeps their items in sorted
    // chunks of up to 256): random inserts and removals, chunks emptied, a
    // copy kept while the original changes, set operations, order and
    // equality, maps as keys and in sets, min and max
    """
    use std.lists
    use std.maps
    use std.sets
    fn random(i: int): int { (i * 1103515245 + 12345) % 2147483648 % 5000 }
    [:] -> mut m: [int: string]
    0..4000 >> for i { m >> set(random(i), "v{i}") => m }
    m -> kept
    0..4000 >> for i { if i % 3 == 0 { m >> remove(random(i)) => m } }
    0..1000 >> for i { m >> remove(i) => m }
    [m >> length, kept >> length] >> print
    m >> maps.entries >> lists.take(3) >> print
    kept >> maps.keys >> std.lists.drop(2990) >> print
    m >> get(4999) >> print
    m >> get(17) >> print
    kept >> get_or(17, "none") >> print
    (m == kept) >> print
    ((kept >> maps.entries >> std.lists.reverse >> maps.from_entries) == kept) >> print
    (m >> maps.entries < kept >> maps.entries) >> print
    0..3000 >> for i { random(i * 7) } >> Set -> mut a
    1000..4000 >> for i { i } >> Set -> b
    [a >> length, b >> length] >> print
    [a >> sets.union(b) >> length, a >> sets.intersection(b) >> length, a >> sets.difference(b) >> length] >> print
    [a >> sets.min, a >> sets.max, Set([0]) >> remove(0) >> sets.min] >> print
    (a >> sets.intersection(b) >> sets.is_subset(a)) >> print
    0..3000 >> for i { a >> push(i * 2) => a }
    a >> length >> print
    0..1000 >> for i { a >> remove(i) => a }
    (a >> length, a >> has(999), a >> has(1000)) >> print
    a >> for x { if x > 5990 { x } } >> print
    [Set([3, 1]): "x", Set([1, 2]): "y"] -> by_set
    by_set >> print
    by_set >> get(Set([1, 3])) >> print
    Set([["b": 2], ["a": 1], ["b": 2]]) >> print
    """,
    // slicing a list nothing else holds cuts it in place, releasing what it
    // leaves out; a list held elsewhere is copied and keeps its items
    """
    use std.lists
    [1, 2, 3, 4, 5] -> held
    held >> slice(1..3) -> part
    [held, part] >> print
    0..10 >> for i { "t{i}" } -> mut texts
    texts >> slice(2..8) => texts
    texts >> slice(0..(texts >> length) - 1) => texts
    texts >> lists.drop(2) => texts
    texts >> slice(5..9) >> print
    texts >> print
    0..1000 >> for i { [i] } -> mut queue
    while queue >> length > 1 { queue >> lists.drop(1) => queue }
    queue >> print
    """,
    // a value handed over by a read that a later statement of its block
    // assigns again (maps.pop, then set back), and the cases that must keep
    // it: a jump between, a function reading the global between, a read in
    // a lambda, a mention between, a tuple assignment, a name bound again
    """
    use std.maps
    ["k": [0]] -> mut db
    fn peek(): int { db >> get("k") ?>> length ?? -1 }
    0 -> mut i
    while i < 20 {
      db >> maps.pop("k") -> (found, rest)
      rest >> set("k", (found ?? []) ++ [i]) => db
      i + 1 => i
    }
    db >> print
    0 => i
    while true {
      db >> maps.pop("k") -> (found, rest)
      if i == 2 { break }
      rest >> set("k", (found ?? []) ++ [i]) => db
      i + 1 => i
    }
    db >> get("k") ?>> length >> print
    db >> maps.pop("k") -> (found, rest)
    peek() >> print
    rest >> set("k", found ?? []) => db
    db >> maps.pop("k") -> (later, kept)
    fn() { db >> length }() >> print
    kept >> set("k", later ?? []) => db
    fn grow(start: [string: [int]], n: int): ([string: [int]], int) {
      start -> mut state
      0 -> mut sum
      0 -> mut j
      while j < n {
        state >> maps.pop("a") -> (xs, rest)
        (xs ?? []) >> length => sum
        (rest >> set("a", (xs ?? []) ++ [j]), sum + j) => (state, sum)
        j + 1 => j
      }
      state >> maps.pop("a") -> (xs, rest)
      rest -> state
      (state >> set("b", xs ?? []), sum)
    }
    grow(["a": [7]], 5) >> print
    [1, 2] -> mut ys
    ys ++ [3] -> zs
    ys >> print
    zs => ys
    ys >> print
    ["n": 1] >> maps.update("n", 0, fn(n) { n + 1 }) >> maps.update("m", 10, fn(n) { n * 2 }) >> print
    ["x": [1]] >> maps.pop("x") >> print
    ["x": [1]] >> maps.pop("y") >> print
    """,
    // std.crypto's digests, signatures, key derivation and passwords, and
    // std.binary's base64
    CryptoTests.Program,
    // std.crypto's signatures and JWKs
    SignatureTests.Program,
    // std.regex, written in Fors: patterns checked against .NET's on the VM
    RegexTests.NativeProgram(),
    // std.bits, every function, and CRC-32 written with them
    "use std.bits\n" + BitsTests.Crc32Program
    + "\n[12 >> bits.and(10), 12 >> bits.or(10), 12 >> bits.xor(10), bits.not(5), 1 >> bits.shift_left(63), "
    + "-1 >> bits.shift_right(60), -16 >> bits.shift_right_signed(2), -1 >> bits.count_ones] >> print",
    // `++` adding in place to text, bytes and lists nothing else holds,
    // across size classes, while values taken before keep what they had
    """
    fn build() {
      "" -> mut text
      bytes("") -> mut data
      [] -> mut items: [string]
      "" -> mut kept
      0..300 >> for i {
        text ++ "{i % 10}" => text
        data ++ bytes([i % 256]) => data
        items ++ ["{i}"] => items
        if i == 17 { text -> copy
          copy => kept }
      }
      text >> length >> print
      text >> slice(0..12) >> print
      kept >> print
      data >> length >> print
      data >> slice(250..256) >> print
      items >> length >> print
      items >> slice(298..300) >> print
      text -> same
      same ++ same >> length >> print
      text >> length >> print
      items ++ items >> length >> print
      "é" -> mut word
      0..5 >> for _ { word ++ "👋" => word }
      word >> print
    }
    build()
    """,
    // reads handed over before a return, in loops, branches and lambdas
    """
    fn grow(xs: [int], n: int): [int] {
      if n > 3 { return xs >> push(0) }
      xs >> push(n)
    }
    fn seek(m: [string: int], n: int): [string: int] {
      0 -> mut i
      while i < n {
        if i == 5 { return m >> set("found", i) }
        m >> set("k{i}", i) -> _ignored
        i + 1 => i
      }
      m
    }
    fn each(xs: [int], ys: [int]): [[int]] {
      if ys == [] { return [] }
      return ys >> for y { xs >> push(y) }
    }
    fn inner(xs: [int]): [int] {
      xs >> std.lists.map(fn(x) { if x > 1 { return x * 10 }
        x }) -> ys
      ys ++ xs
    }
    [1, 2] >> grow(9) >> print
    [1, 2] >> grow(1) >> print
    ["a": 1] >> seek(9) >> print
    ["a": 1] >> seek(3) >> print
    [1] >> each([2, 3]) >> print
    [1] >> each([]) >> print
    [1, 2, 3] >> inner >> print
    """,
    "fn fib(n: int): int { if n < 2 { n } else { fib(n - 1) + fib(n - 2) } }\n20 >> fib >> print",
    "0 -> mut i\n0 -> mut sum\nwhile i < 1000 {\n  sum + i % 7 => sum\n  i + 1 => i\n}\nsum >> print",
    "0 -> mut sum\n0..1000 >> for i { sum + i % 7 => sum }\nsum >> print",
    "fn step(sum: int, i: int): int { sum + i % 7 }\n0 -> mut sum\n0..100 >> for i { step(sum, i) => sum }\n"
    + "sum >> print",
    """
    fn is_even(n: int): bool { n % 2 == 0 }
    fn countdown(n: int) {
      n -> mut k
      while k > 0 {
        if k == 2 {
          k - 1 => k
          continue
        }
        k >> print
        k - 1 => k
      }
    }
    7 >> is_even >> print
    (is_even(4) && !is_even(3)) >> print
    (false || 1 < 2) >> print
    countdown(4)
    0 -> mut total
    1..=5 >> for i {
      if i == 4 { break }
      total + i => total
    }
    total >> print
    -(5 - 8) >> print
    (-7 / 2) >> print
    (-7 % 2) >> print
    (true < false) >> print
    """,
    "1 >> print\n9223372036854775807 + 1 >> print",
    "fn f(n: int): int { 10 / n }\n2 >> f >> print\n0 >> f >> print",
    "(-9223372036854775807 - 1) % -1 >> print",
    """
    "hello" >> print
    "héllo 👋" -> greeting
    greeting >> print
    greeting >> length >> print
    "" >> length >> print
    "a" ++ "b" ++ "c" >> print
    "tab\there, a \"quote\" and \\ \{braces\}" >> print
    "n = {6 * 7}, {true}, {-5} and {"x"}" >> print
    -9223372036854775807 - 1 >> string >> print
    ("ab" == "a" ++ "b") >> print
    ("ab" != "ab") >> print
    """,
    """
    fn shout(s: string): string { s ++ "!" }
    fn pick(yes: bool): string { if yes { "yes" } else { "no" } }
    "hi" >> shout >> print
    pick(false) >> print
    "" -> mut acc
    1..=3 >> for i { acc ++ "{i}," => acc }
    acc >> print
    acc >> length >> print
    """,
    "\"before\" >> print\n1 / 0 >> print",
    // every way a text's reference is taken and given up: loops left by
    // break and continue, returns from inside loops, borrowed parameters,
    // texts thrown away, blocks, an if without an else, reassignments
    """
    fn first_long(n: int): string {
      0 -> mut i
      while i < n {
        "word {i}" -> w
        if w >> length > 6 { return w }
        i + 1 => i
      }
      "none"
    }
    fn label(n: int): string {
      "n" -> prefix
      if n > 2 { return prefix ++ " big" }
      prefix ++ " small"
    }
    fn shout(s: string) { s ++ "!" >> print }
    fn same(s: string): string { s }
    "x" -> mut acc
    0..20 >> for i {
      "{i}" -> s
      if i % 3 == 0 { continue }
      if i > 10 { break }
      acc ++ s => acc
    }
    acc >> print
    first_long(20) >> print
    first_long(2) >> print
    label(1) >> print
    label(5) >> print
    shout("hey")
    "kept" -> kept
    kept >> same >> same >> print
    kept ++ "!"
    {
      "inner" -> t
      t ++ t
    } >> print
    if kept >> length > 0 { kept ++ "?" }
    0 -> mut k
    while k < 3 {
      "{k}" -> piece
      piece ++ piece
      k + 1 => k
    }
    ("a" ++ "b" == "ab") >> print
    "z" -> mut g
    "y" => g
    g ++ g => g
    g ++ g => g
    g >> print
    "{g}{g}" >> length >> print
    """,
    // lists of every kind of item, made, joined, pushed onto, read, compared,
    // looped over and printed as the VM prints them
    """
    fn total(xs: [int]): int {
      0 -> mut sum
      xs >> for x { sum + x => sum }
      sum
    }
    fn words(n: int): [string] {
      [] -> mut out: [string]
      0..n >> for i { out >> push("w{i}") => out }
      out
    }
    [1, 2, 3] -> xs
    xs >> print
    xs >> length >> print
    xs >> total >> print
    total([]) >> print
    xs ++ [4] >> print
    [] >> print
    xs >> push(9) >> print
    (xs >> get(1) ?? -1) >> print
    (xs >> get(7) ?? -1) >> print
    (xs >> get(-1) ?? -1) >> print
    words(3) >> print
    ["a \"q\"", "tab\t", "\{x}", "é 👋", "back\\slash"] >> print
    [true, false] >> print
    [[1, 2], [], [3]] >> print
    "list: {xs} and {["a"]}" >> print
    xs >> string >> length >> print
    (xs == [1, 2, 3]) >> print
    (xs != [1, 2]) >> print
    ([["a"], []] == [["a"], []]) >> print
    ([[1]] == [[2]]) >> print
    """,
    // lists holding lists and texts, through loops left by break, continue
    // and return, so every reference is given up
    """
    fn first_long(xs: [string]): string {
      xs >> for w {
        if w >> length > 2 { return w }
      }
      "none"
    }
    fn grid(size: int): [[int]] {
      [] -> mut rows: [[int]]
      0..size >> for row {
        [] -> mut line: [int]
        0..row >> for column { line >> push(column) => line }
        rows >> push(line) => rows
      }
      rows
    }
    ["a", "abc", "de"] >> first_long >> print
    ["a"] >> first_long >> print
    grid(4) -> g
    g >> print
    g >> for line {
      if line >> length == 0 { continue }
      if line >> length > 2 { break }
      line >> print
    }
    [["x", "y"], ["z"]] >> for pair {
      pair >> for w { w >> print }
    }
    ["kept"] -> mut held
    held >> push("more") => held
    held ++ held => held
    held >> print
    (g >> get(2) ?? []) >> print
    (g >> get(9) ?? [7]) >> print
    """,
    // lists whose items the checker infers, with no type written: from what
    // is pushed, from the other side of a join, from a return type
    """
    fn words(n: int): [string] {
      [] -> mut out
      0..n >> for i { out >> push("w{i}") => out }
      out
    }
    fn nothing_yet(): [int] { [] }
    [[1], []] -> nested
    nested >> print
    (if nested >> length > 1 { [] } else { [5] }) -> picked
    picked >> push(3) >> print
    words(2) >> print
    nothing_yet() >> length >> print
    [] -> mut grid
    grid >> push(["a"]) => grid
    grid >> push([]) => grid
    grid >> print
    """,
    // floats: literals, arithmetic in IEEE's way, the total order, and
    // printed as the VM prints them
    """
    1.5 + 2.25 >> print
    [0.1 + 0.2, 1e21, 1.5e-7, -0.0, 100.0, 1e16, 1e17, 0.0001, 1e-5] >> print
    (1.0 / 0.0) >> print
    (-1.0 / 0.0) >> print
    (0.0 / 0.0) >> print
    (7.5 % 2.0) >> print
    -2.5 >> print
    (0.0 / 0.0 == 0.0 / 0.0) >> print
    (-0.0 == 0.0) >> print
    (1.5 < 2.5) >> print
    (0.0 / 0.0 > 1e300) >> print
    3 >> float >> print
    "x = {2.5}" >> print
    [(1.5, "a")] >> print
    """,
    // optionals: none, ??, ?>>, narrowing, the binding if, get, last, an if
    // without an else, and none in lists and tuples
    """
    fn find(xs: [int], wanted: int): int? {
      xs >> for x { if x == wanted { return x } }
      none
    }
    fn label(n: int?): string {
      if n == none { return "nothing" }
      "got {n + 1}"
    }
    [3, 9, 4] -> xs
    (xs >> get(1) ?? -1) >> print
    (xs >> get(5) ?? -1) >> print
    xs >> get(0) >> print
    xs >> get(7) >> print
    [] -> empty: [string]
    empty >> last >> print
    xs >> last >> print
    find(xs, 9) >> print
    find(xs, 8) >> print
    label(find(xs, 4)) >> print
    label(none) >> print
    if find(xs, 3) -> found { "found {found}" >> print } else { "no" >> print }
    if find(xs, 5) -> found { "found {found}" >> print } else { "no" >> print }
    (if xs >> length > 2 { "long" }) >> print
    (if xs >> length > 9 { "long" }) >> print
    xs >> get(2) ?>> string >> print
    xs >> get(9) ?>> string >> print
    ["a", "b"] >> get(1) ?>> string >> print
    none -> mut best
    xs >> for x { if best == none || x > (best ?? 0) { x => best } }
    best >> print
    [1, none, 3] >> print
    (1, none) -> pair
    pair >> print
    ("kept" ?? "never") >> print
    0..5 >> for i { xs >> get(i) ?? continue } >> print
    """,
    // tuples: made, read, taken apart in binds, loops and assignments,
    // compared and printed
    """
    fn swap(p: (int, string)): (string, int) { (p.1, p.0) }
    (1, "one") -> pair
    pair >> print
    pair.0 >> print
    pair.1 >> print
    pair >> swap >> print
    pair -> (number, word)
    "{number} {word}" >> print
    [(1, "a"), (2, "b")] >> for (n, w) { "{w}{n}" } >> print
    (0, 1) -> mut (a, b)
    0..10 >> for _ { (b, a + b) => (a, b) }
    a >> print
    ((1, "a") == (1, "a")) >> print
    ((1, "a") < (1, "b")) >> print
    ((1, ("x", [2])), true) >> print
    (3, 4) >> then (x, y) { x * y } >> print
    """,
    // structs: made with fields in any order and defaults, read, copied
    // with changes, changed through a path, compared and printed
    """
    struct Point { x: int, y: int = 0 }
    struct Line { from: Point, to: Point, name: string = "line" }
    fn length_squared(l: Line): int {
      (l.to.x - l.from.x) * (l.to.x - l.from.x) + (l.to.y - l.from.y) * (l.to.y - l.from.y)
    }
    Point(y: 2, x: 1) -> p
    p >> print
    Point(x: 5) >> print
    p.x + p.y >> print
    p with(y: 9) >> print
    p >> print
    Line(from: p, to: Point(x: 4, y: 6)) -> mut l
    l >> print
    l >> length_squared >> print
    10 => l.to.x
    l >> print
    "named" => l.name
    l.name >> print
    (p == Point(x: 1, y: 2)) >> print
    (p == Point(x: 1, y: 3)) >> print
    [p, Point(x: 0)] >> print
    """,
    // enums and match: cases with and without values, named values, nested
    // patterns, literals, tuples, optionals and guards on the value's case
    """
    enum Shape { Circle(int), Rect(width: int, height: int), Empty }
    enum Tree { Leaf(int), Node(Tree, Tree) }
    fn area(s: Shape): int {
      s >> match {
        Circle(r) { 3 * r * r }
        Rect(width, height) { width * height }
        Empty { 0 }
      }
    }
    fn sum(t: Tree): int {
      t >> match {
        Leaf(n) { n }
        Node(left, right) { sum(left) + sum(right) }
      }
    }
    fn describe(n: int?): string {
      n >> match {
        none { "none" }
        0 { "zero" }
        1 { "one" }
        other { "many: {other}" }
      }
    }
    [Circle(2), Rect(width: 3, height: 4), Empty, Rect(height: 1, width: 5)] -> shapes
    shapes >> print
    shapes >> for s { s >> area } >> print
    Node(Leaf(1), Node(Leaf(2), Leaf(3))) -> tree
    tree >> print
    tree >> sum >> print
    describe(none) >> print
    describe(0) >> print
    describe(1) >> print
    describe(7) >> print
    (Circle(2) == Circle(2)) >> print
    (Circle(2) == Empty) >> print
    (1, "a") >> match {
      (0, _) { "zero" }
      (n, "a") { "a with {n}" }
      _ { "other" }
    } >> print
    Ok(5) -> result
    result >> match {
      Ok(n) { n * 2 }
      Err(_) { 0 }
    } >> print
    """,
    // functions as values: lambdas, closures copying the locals they use,
    // named functions passed along, functions returning functions
    """
    fn twice(f: fn(int): int, x: int): int { f(f(x)) }
    fn adder(n: int): fn(int): int { fn(x) { x + n } }
    fn shout(s: string): string { s ++ "!" }
    fn apply_all(fs: [fn(string): string], s: string): string {
      s -> mut out
      fs >> for f { f(out) => out }
      out
    }
    twice(fn(x: int): int { x * 3 }, 2) >> print
    adder(10) -> add10
    add10(5) >> print
    twice(add10, 1) >> print
    "hey" -> greeting
    fn(name: string): string { "{greeting}, {name}" } -> greet
    greet("you") >> print
    apply_all([shout, fn(s: string): string { s ++ "?" }, shout], "hi") >> print
    shout -> loud
    loud("a") >> print
    adder(1)(2) >> print
    (shout == shout) >> print
    """,
    // generic functions: one copy per set of types they are used with
    """
    fn first[T](xs: [T]): T? { xs >> get(0) }
    fn pair[A, B](a: A, b: B): (A, B) { (a, b) }
    fn map[T, U](items: [T], run: fn(T): U): [U] { items >> for item { item >> run } }
    fn largest[T: Ordered](items: [T]): T? {
      none -> mut best
      items >> for item { if best == none || item > (best ?? item) { item => best } }
      best
    }
    fn count_down[T](xs: [T], n: int): int { if n == 0 { xs >> length } else { count_down(xs, n - 1) } }
    first([3, 4]) >> print
    first(["a"]) >> print
    [] -> none_yet: [bool]
    first(none_yet) >> print
    pair(1, "one") >> print
    pair([true], (1.5, none)) >> print
    [1, 2, 3] >> map(fn(n: int): string { "#{n}" }) >> print
    ["a", "bb"] >> map(fn(s: string): int { s >> length }) >> print
    largest([3, 9, 4]) >> print
    largest(["pear", "apple"]) >> print
    largest([(1, "b"), (1, "c")]) >> print
    count_down([1, 2], 3) >> print
    """,
    // Result: ?>> on the Ok's value, ?? for a fallback, ? passing an Err on
    """
    fn parse(text: string): Result[int, string] {
      if text == "one" { Ok(1) } else text == "two" { Ok(2) } else { Err("not a number: {text}") }
    }
    fn sum(a: string, b: string): Result[int, string] {
      parse(a)? -> x
      parse(b)? -> y
      Ok(x + y)
    }
    fn times10(n: int): int { n * 10 }
    fn described(n: int): Result[string, string] { Ok("got {n}") }
    fn first_even(xs: [int]): int? {
      xs >> get(0)? -> x
      if x % 2 == 0 { x } else { none }
    }
    parse("one") >> print
    parse("six") >> print
    (parse("two") ?? 0) >> print
    (parse("ten") ?? -1) >> print
    parse("two") ?>> times10 >> print
    parse("x") ?>> times10 >> print
    parse("one") ?>> described >> print
    sum("one", "two") >> print
    sum("one", "three") >> print
    first_even([4, 1]) >> print
    first_even([3]) >> print
    first_even([]) >> print
    """,
    // maps: literals in key order, get, get_or, has, set, remove, length,
    // their entries, keys and values, equality and printing
    """
    ["pear": 3, "apple": 1, "fig": 2] -> stock
    stock >> print
    stock >> get("fig") >> print
    stock >> get("kiwi") >> print
    stock >> get_or("kiwi", 0) >> print
    stock >> has("apple") >> print
    stock >> has("kiwi") >> print
    stock >> set("kiwi", 7) -> more
    more >> print
    more >> set("pear", 30) >> print
    more >> remove("apple") >> print
    more >> remove("melon") >> length >> print
    stock >> print
    [:] -> mut counts: [string: int]
    ["a", "b", "a", "c", "b", "a"] >> for word {
      counts >> set(word, (counts >> get_or(word, 0)) + 1) => counts
    }
    counts >> print
    counts >> std.maps.keys >> print
    counts >> std.maps.values >> print
    counts >> std.maps.entries >> for (k, v) { "{k}={v}" } >> print
    ([(1, 2): "a", (0, 5): "b"]) >> print
    ([1: [2]] == [1: [2]]) >> print
    ([1: 2] == [1: 3]) >> print
    [:] -> nothing: [int: int]
    nothing >> print
    """,
    // sets: made from lists, kept in order and once each, grown, shrunk,
    // asked about, combined and looped over
    """
    Set([3, 1, 3, 2]) -> s
    s >> print
    s >> length >> print
    s >> has(2) >> print
    s >> has(5) >> print
    s >> push(0) >> print
    s >> push(3) >> print
    s >> remove(1) >> print
    s >> for x { x * 10 } >> print
    s >> std.sets.to_list >> print
    std.sets.union(s, Set([9, 1])) >> print
    std.sets.intersection(s, Set([2, 3, 4])) >> print
    std.sets.difference(s, Set([2])) >> print
    std.sets.is_subset(Set([1, 2]), s) >> print
    std.sets.min(s) >> print
    std.sets.max(s) >> print
    Set(["b", "a"]) >> print
    Set([(1, "x"), (0, "y")]) >> print
    (Set([1, 2]) == Set([2, 1])) >> print
    """,
    // the standard library's functions written in Fors, compiled in
    """
    use std.lists
    [1, 2, 3, 4] -> xs
    xs >> lists.map(fn(n: int): int { n * n }) >> print
    xs >> lists.filter(fn(n: int): bool { n % 2 == 0 }) >> print
    xs >> lists.reverse >> print
    xs >> lists.all(fn(n: int): bool { n > 0 }) >> print
    xs >> lists.any(fn(n: int): bool { n > 3 }) >> print
    xs >> lists.first >> print
    ["a", "b"] >> lists.enumerate >> print
    lists.zip(xs, ["a", "b"]) >> print
    xs >> lists.take(2) >> print
    xs >> lists.drop(3) >> print
    xs >> lists.windows(2) >> print
    xs >> lists.chunks(3) >> print
    [[1], [], [2, 3]] >> lists.flatten >> print
    xs >> lists.find(fn(n: int): bool { n > 2 }) >> print
    xs >> lists.index_of(3) >> print
    xs >> lists.count(fn(n: int): bool { n > 1 }) >> print
    xs >> lists.fold(100, fn(total: int, n: int): int { total - n }) >> print
    xs >> lists.product >> print
    [3, 1, 3, 2] >> lists.unique >> print
    ["a", "b", "a"] >> lists.frequencies >> print
    [[1, 2], [3, 4]] >> lists.transpose >> print
    lists.repeat("ab", 3) >> print
    xs >> lists.insert(1, 9) >> print
    xs >> slice(1..3) >> print
    xs >> has(3) >> print
    xs >> set(0, 7) >> print
    [5, 3, 9, 1, 3] >> lists.sort >> print
    ["pear", "Apple", "fig"] >> lists.sort >> print
    [(2, "b"), (1, "z"), (2, "a")] >> lists.sort >> print
    [4, 8, 2] >> lists.min >> print
    [4, 8, 2] >> lists.max >> print
    ["b", "a"] >> lists.sort_by(fn(s: string): string { s }) >> print
    [1, 2, 3] >> lists.sum >> print
    [1.5, 2.25] >> lists.sum >> print
    """,
    // text: std.strings' natives and the functions written over them
    """
    use std.strings
    "héllo, wörld 👋" -> text
    text >> strings.chars >> print
    "a\nb\r\nc\n" >> strings.lines >> print
    "a,,b" >> strings.split(",") >> print
    "  padded  " >> strings.trim >> print
    "  padded  " >> strings.trim_start >> print
    "  padded  " >> strings.trim_end >> print
    text >> strings.starts_with("hé") >> print
    text >> strings.ends_with("👋") >> print
    text >> strings.contains("wör") >> print
    ["a", "b", "c"] >> strings.join("-") >> print
    "a-b-a" >> strings.replace("a", "x") >> print
    text >> strings.upper >> print
    "ÅSA ß" >> strings.lower >> print
    text >> strings.index_of("w") >> print
    text >> strings.index_of("q") >> print
    "banana" >> strings.count("an") >> print
    "x1 y-23 z456" >> strings.ints >> print
    ["7", "x", "", " "] >> for s { (s >> strings.is_digit, s >> strings.is_letter, s >> strings.is_space) } >> print
    "A" >> strings.code >> print
    128075 >> strings.from_code >> print
    text >> slice(1..5) >> print
    text >> slice(10..99) >> print
    "  the quick   brown fox " >> strings.words >> print
    "ab" >> strings.repeat(3) >> print
    "abc" >> strings.reverse >> print
    "key=value" >> strings.split_once("=") >> print
    "7" >> strings.pad_left(3, "0") >> print
    """,
    // numbers from text, between ints and floats, and std.floats
    """
    "42" >> int >> print
    "-7" >> int >> print
    "+3" >> int >> print
    parse_int("12") >> print
    parse_int("1.5") >> print
    "2.5" >> float >> print
    "1e3" >> float >> print
    parse_float("x") >> print
    2.9 >> int >> print
    -2.9 >> int >> print
    std.floats.sqrt(2.0) >> print
    std.floats.floor(2.7) >> print
    std.floats.ceil(2.1) >> print
    std.floats.round(2.5) >> print
    std.floats.round(-2.5) >> print
    std.floats.pow(2.0, 10.0) >> print
    std.floats.is_nan(0.0 / 0.0) >> print
    std.floats.is_finite(1.0 / 0.0) >> print
    (std.floats.pi() > 3.14) >> print
    """,
    // local functions, calling themselves, copying what they use
    """
    fn count_down(n: int): [int] {
      fn go(k: int): [int] { if k == 0 { [] } else { [k] ++ go(k - 1) } }
      go(n)
    }
    fn scaled(xs: [int], factor: int): [int] {
      fn times(x: int): int { x * factor }
      xs >> for x { times(x) }
    }
    count_down(4) >> print
    scaled([1, 2], 3) >> print
    """,
    // a group of local functions calling each other: copying text from
    // around them, a sibling passed as a value, a sibling used in a lambda,
    // and a parameter named like a value another member copies
    """
    fn parity(n: int, yes: string, no: string): string {
      fn is_even(k: int): string { if k == 0 { yes } else { is_odd(k - 1) } }
      fn is_odd(k: int): string { if k == 0 { no } else { is_even(k - 1) } }
      fn yes_twice(yes: string): string { yes ++ yes }
      is_even(n) ++ " " ++ yes_twice("!")
    }
    fn walk(xs: [int], label: string): [string] {
      fn first(k: int): string { "{label}{k}" }
      fn all(): [string] { xs >> std.lists.map(first) }
      fn later(): fn(): [string] { fn() { all() } }
      later()()
    }
    parity(7, "even", "odd") >> print
    parity(10, "even", "odd") >> print
    walk([1, 2], "n") >> print
    """,
    // a trait's function as a value: for a struct and int, inside a generic
    // function, bound to a variable, and a default body
    """
    trait Show {
      fn show(value: Self): string
      fn shout(value: Self): string { (value >> show) ++ "!" }
    }
    struct P { x: int }
    impl Show for P { fn show(p: P): string { "P{p.x}" } }
    impl Show for int { fn show(n: int): string { "i{n}" } }
    fn all[T: Show](xs: [T]): [string] { xs >> std.lists.map(show) }
    [P(x: 1), P(x: 2)] >> std.lists.map(show) >> print
    [3] >> all >> print
    show -> f: fn(int): string
    f(4) >> print
    [5, 6] >> std.lists.map(shout) >> print
    """,
    // sequences: every stage of std.seqs (compiled from its Fors twins of
    // the std.system.seq_… natives) and the readers written in Fors
    """
    use std.seqs
    seqs.count_from(1) >> seqs.map(fn(n) { n * n }) >> seqs.filter(fn(n) { n % 2 == 1 }) >> seqs.take(5)
      >> seqs.to_list >> print
    seqs.from([1, 2, 3, 4, 5]) >> seqs.windows(2) >> seqs.to_list >> print
    seqs.from([1, 2, 3, 4, 5]) >> seqs.chunks(2) >> seqs.to_list >> print
    seqs.from(["a", "b"]) >> seqs.enumerate >> seqs.to_list >> print
    seqs.zip(seqs.repeat("x"), seqs.from([1, 2])) >> seqs.to_list >> print
    seqs.from([1, 0, 2]) >> seqs.flat_map(fn(n) { seqs.repeat(n) >> seqs.take(n) }) >> seqs.to_list >> print
    seqs.iterate(1, fn(n) { n * 2 }) >> seqs.take_while(fn(n) { n < 100 }) >> seqs.to_list >> print
    seqs.unfold(10, fn(n: int): (int, int)? { if n <= 0 { none } else { (n, n - 3) } }) >> seqs.drop(1)
      >> seqs.to_list >> print
    seqs.from([1, 2, 3]) >> seqs.scan(0, fn(a, n) { a + n }) >> seqs.to_list >> print
    seqs.concat(seqs.from([1]), seqs.empty()) >> seqs.drop_while(fn(n) { n < 0 }) >> seqs.to_list >> print
    seqs.from([3, 4]) >> seqs.sum >> print
    seqs.count_from(1) >> seqs.find(fn(n) { n * n > 50 }) >> print
    seqs.from(["a", "bb"]) >> seqs.fold(0, fn(a, s) { a + (s >> length) }) >> print
    """,
    // a for over a sequence and 1..: break, break x, continue, a tuple
    // pattern, return from inside, and sequences made in a loop
    """
    use std.seqs
    1.. >> seqs.map(fn(n) { n * 3 }) -> threes
    threes >> for t {
      if t > 20 { break }
      if t % 2 == 0 { continue }
      t >> print
    }
    threes >> for t {
      if t > 9 { break t }
      t
    } >> print
    seqs.from([(1, "a"), (2, "b")]) >> for (n, s) { "{s}{n}" } >> print
    fn first_big(s: seqs.Seq[int]): int {
      s >> for n { if n > 100 { return n } }
      0
    }
    first_big(5.. >> seqs.map(fn(n) { n * n })) >> print
    seqs.from([1, 2]) >> for x { (1..) >> seqs.take(x) >> seqs.to_list } >> print
    """,
    // floats.format (rounding from the exact value, a tie to the even
    // digit, as the VM's) and math.sum_range, ending in an overflow
    """
    use std.floats
    use std.math
    [2.5, 3.5, 0.125, 1.005, -0.0, -0.001, 1e21, 123.456] >> for x {
      "{x >> floats.format(0)} {x >> floats.format(2)} {x >> floats.format(5)}"
    } >> print
    [1.0 / 0.0, 0.0 / 0.0, -1.0 / 0.0] >> for x { x >> floats.format(3) } >> print
    (1..=100) >> math.sum_range >> print
    (5..1) >> math.sum_range >> print
    (-10..=10) >> math.sum_range >> print
    (0..4000000000) >> math.sum_range >> print
    (0..5000000000) >> math.sum_range >> print
    """,
    // found by the corpus check: a parameter called twice through a pipe
    // (`x >> run >> run` runs the outer call's callee, written last, first,
    // so it is not the last use), and a for whose rounds give none
    """
    fn twice(run: fn(int): int, x: int): int { x >> run >> run }
    twice(fn(x: int): int { x * 3 }, 2) >> print
    [1, 2, 3] >> for n {} >> print
    [1, 2] >> for n { n -> m } >> print
    0 -> mut sum
    0..10 >> for i { sum + i => sum } >> print
    sum >> print
    """,
    // local time, through the machine's offset from UTC
    """
    use std.time.{timestamps, date_times}
    timestamps.parse("2026-11-12T14:30:00Z") >> match {
      Ok(t) {
        t >> timestamps.format_local >> print
        t >> timestamps.to_local >> date_times.format >> print
      }
      Err(e) { e >> print }
    }
    """,
    // std.time.zones: Stockholm's changes, the rule decades ahead, the
    // southern hemisphere, times the clocks skip or show twice, a day that
    // starts when the clocks jump past midnight, and names that aren't there
    """
    use std.time.{zones, timestamps, dates, date_times, durations}
    use std.time.timestamps.Resolved
    zones.named("Europe/Stockholm") >> expect("there") -> sweden
    zones.named("Australia/Sydney") >> expect("there") -> sydney
    zones.named("America/Santiago") >> expect("there") -> santiago
    ["2026-03-29T00:59:59Z", "2026-03-29T01:00:00Z", "2026-10-25T01:00:00Z", "2087-03-30T01:00:00Z"] >> for text {
      text >> timestamps.parse >> expect("") -> t
      "{t >> timestamps.format_in(sweden)} {t >> timestamps.abbreviation_in(sweden)} {t >> timestamps.format_in(sydney)}" >> print
    }
    ["2026-03-29T02:30:00", "2026-10-25T02:30:00", "2026-07-01T12:00:00"] >> for text {
      text >> date_times.parse >> expect("") -> local
      local >> timestamps.resolve_in(sweden) >> match {
        Exactly(moment) { "exactly {moment >> timestamps.format}" }
        Gap(earlier, later) { "gap {earlier >> timestamps.format} {later >> timestamps.format}" }
        Twice(earlier, later) { "twice {earlier >> timestamps.format} {later >> timestamps.format}" }
      } >> print
      local >> timestamps.from_zone(sweden) >> timestamps.to_zone(sweden) >> date_times.format >> print
    }
    [dates.new(2026, 3, 29), dates.new(2026, 10, 25)] >> for made {
      made >> expect("") -> day
      day >> timestamps.start_of_day(sweden) -> start
      timestamps.between(start, day >> dates.add_days(1) >> timestamps.start_of_day(sweden)) >> durations.to_seconds >> print
    }
    dates.new(2026, 9, 6) >> expect("") >> timestamps.start_of_day(santiago) >> timestamps.format_in(santiago) >> print
    ["Europe/Stockolm", "../etc/passwd", "Mars/Olympus"] >> for name { zones.named(name) } >> print
    durations.minutes(330) >> zones.fixed -> india
    "2026-07-01T12:00:00Z" >> timestamps.parse >> expect("") >> timestamps.format_in(india) >> print
    zones.from_tzif("x", bytes("TZif, but no more")) >> print
    """,
    // std.http.serving: a client's calls against a server for the length of
    // a call, and the requests that arrived
    """
    use std.http
    use std.http.Request
    fn answer(r: Request): http.Response {
      if r.path == "/missing" { http.not_found() } else { "{r.path} {r.query}" >> http.text }
    }
    http.serving(answer, fn(base) {
      ["{base}/a?x=1", "{base}/missing"] >> for url { url >> http.get ?>> then r { (r.status, r.body >> std.binary.to_text ?? "") } }
    }) -> (got, requests)
    got >> print
    requests >> for r { "{r.path} {r >> http.header("user-agent") ?? "-"}" } >> print
    """,
    // a list of floats in a program running tasks, whose equality helper
    // (returning a zeroext i1) checks the failing flag after comparing
    """
    use std.tasks
    "{[1.0, 2.0] >> length}" >> print
    ([1.5, 2.5] == [1.5, 2.5]) >> print
    [2.0, 1.0] >> std.lists.sort >> print
    """,
    // the machine's zone, worked out once and read from tasks
    """
    use std.time.{zones, timestamps}
    use std.tasks
    zones.local().name -> here
    [1, 2, 3, 4] >> tasks.map(fn(n) { zones.local().name == here }) >> print
    "2026-01-15T12:00:00Z" >> timestamps.parse >> expect("") -> winter
    ((winter >> timestamps.to_local >> timestamps.from_local) == winter) >> print
    """,
    // write, dbg and exit
    """
    "a" >> write
    "b" >> write
    "" >> print
    5 >> dbg >> print
    (1, "x") >> dbg -> pair
    pair >> print
    "bye" >> print
    3 >> exit
    """,
    // traits: impls for a struct, an enum and int, a default body calling
    // the impl's own function, calls on a generic function's T, and orders
    // derived and written by hand
    """
    trait Show {
      fn show(value: Self): string
      fn shout(value: Self): string { (value >> show) ++ "!" }
    }
    struct Point { x: int, y: int }
    enum Light { Red, Green }
    impl Show for Point {
      fn show(p: Point): string { "({p.x}, {p.y})" }
    }
    impl Show for Light {
      fn show(l: Light): string { l >> match { Red { "red" } Green { "green" } } }
      fn shout(l: Light): string { "LIGHT" }
    }
    impl Show for int {
      fn show(n: int): string { "#{n}" }
    }
    fn show_all[T: Show](items: [T]): [string] { items >> for item { item >> show } }
    fn loudest[T: Show](item: T): string { item >> shout }
    Point(x: 1, y: 2) >> show >> print
    Point(x: 1, y: 2) >> shout >> print
    Red >> show >> print
    Green >> shout >> print
    7 >> show >> print
    show_all([Point(x: 0, y: 0), Point(x: 5, y: 6)]) >> print
    show_all([1, 2]) >> print
    loudest(Green) >> print
    loudest(3) >> print
    struct Card { rank: int, name: string }
    impl Ordered for Card {
      fn compare(a: Card, b: Card): int { compare(a.rank, b.rank) }
    }
    struct Pos: Ordered { y: int, x: int }
    [Card(rank: 3, name: "c"), Card(rank: 1, name: "a"), Card(rank: 2, name: "b"), Card(rank: 1, name: "z")]
      >> std.lists.sort >> print
    (Card(rank: 1, name: "x") < Card(rank: 2, name: "a")) >> print
    [Pos(y: 2, x: 1), Pos(y: 1, x: 9), Pos(y: 1, x: 3)] >> std.lists.sort >> print
    [Card(rank: 5, name: "e"), Card(rank: 9, name: "n")] >> std.lists.max >> print
    """,
    // tail calls run in constant stack: recursion a million deep, mutual
    // recursion, a function returning none, a return's value, a match's
    // arm, a local function calling itself and a group calling each other
    """
    fn count(n: int, total: int): int {
      if n == 0 { total } else { count(n - 1, total + 1) }
    }
    fn is_even(n: int): bool { if n == 0 { true } else { is_odd(n - 1) } }
    fn is_odd(n: int): bool { if n == 0 { false } else { is_even(n - 1) } }
    fn down(n: int) { if n > 0 { down(n - 1) } }
    fn joined(n: int, text: string): string {
      if n == 0 { return text }
      joined(n - 1, if n % 100000 == 0 { text ++ "." } else { text })
    }
    fn walk(xs: [int], i: int, sum: int): int {
      xs >> get(i) >> match {
        none { sum }
        x { walk(xs, i + 1, sum + x) }
      }
    }
    fn local(n: int): int {
      fn go(k: int, acc: int): int { if k == 0 { acc } else { go(k - 1, acc + 2) } }
      go(n, 0)
    }
    fn grouped(n: int): bool {
      fn a(k: int): bool { if k == 0 { true } else { b(k - 1) } }
      fn b(k: int): bool { if k == 0 { false } else { a(k - 1) } }
      a(n)
    }
    count(1000000, 0) >> print
    is_even(300000) >> print
    down(500000)
    joined(1000000, "") >> print
    walk(0..200000 >> for i { i }, 0, 0) >> print
    local(1000000) >> print
    grouped(300001) >> print
    """,
    // a hand-written order that differs from the fields' order: aces high,
    // in sort, min, max, `<` and compare
    """
    enum Suit: Ordered { Clubs, Diamonds, Hearts, Spades }
    struct Card { rank: int, suit: Suit }
    impl Ordered for Card {
      fn compare(a: Card, b: Card): int {
        compare(high(a.rank), high(b.rank)) -> by_rank
        if by_rank != 0 { by_rank } else { compare(a.suit, b.suit) }
      }
    }
    fn high(rank: int): int { if rank == 1 { 14 } else { rank } }
    [Card(rank: 1, suit: Clubs), Card(rank: 10, suit: Hearts), Card(rank: 10, suit: Clubs), Card(rank: 2, suit: Spades)]
      -> hand
    hand >> std.lists.sort >> print
    hand >> std.lists.max >> print
    hand >> std.lists.min >> print
    (Card(rank: 1, suit: Clubs) > Card(rank: 13, suit: Spades)) >> print
    compare(Card(rank: 2, suit: Clubs), Card(rank: 1, suit: Clubs)) >> print
    """,
    // files, the environment, the clock and assert_eq, through the standard
    // library's Fors functions over std.system
    """
    use std.io.files
    use std.project
    "notes.txt" >> project.path -> path
    "one\ntwo\n" >> files.write(path) >> print
    "three\n" >> files.append(path) >> print
    path >> files.read_lines >> print
    path >> files.exists >> print
    path >> files.is_file >> print
    path >> files.is_directory >> print
    "missing.txt" >> project.path >> files.read >> match {
      Ok(_) { "found" }
      Err(files.NotFound) { "not found" }
      Err(_) { "other" }
    } >> print
    "sub" >> project.path -> folder
    folder >> files.create_directory >> print
    "sub/inner.txt" >> project.path -> inner
    "x" >> files.write(inner) >> print
    folder >> files.list >> print
    folder >> files.remove >> match { Ok(_) { "removed" } Err(_) { "not empty" } } >> print
    inner >> files.remove >> print
    folder >> files.remove >> print
    path >> files.remove >> print
    path >> files.exists >> print
    std.env.get("FORS_NO_SUCH_VARIABLE_HERE") >> print
    ((std.time.timestamps.now() >> std.time.timestamps.to_utc).date.year > 2000) >> print
    assert_eq(1 + 1, 2)
    assert(true)
    """,
    // a file's lines read a block at a time: many blocks with \r\n, a
    // missing file and a folder
    """
    use std.io.files
    use std.project
    use std.seqs
    "lines.txt" >> project.path -> path
    0..30000 >> for i { "line {i}" } >> std.strings.join("\r\n") >> files.write(path) -> _
    fn count(s: seqs.Seq[string], n: int, last: string): (int, string) {
      s.pull() >> match {
        none { (n, last) }
        (line, rest) { count(rest, n + 1, line) }
      }
    }
    files.lines(path) >> match {
      Ok(s) { count(s, 0, "") >> print }
      Err(e) { e >> files.describe >> print }
    }
    "missing.txt" >> project.path >> files.lines >> match {
      Ok(_) { "?" }
      Err(e) { e >> files.describe }
    } >> std.strings.ends_with("not found") >> print
    "." >> project.path >> files.lines >> match {
      Ok(_) { "?" }
      Err(e) { e >> files.describe }
    } >> std.strings.ends_with("is a folder, not a file") >> print
    path >> files.remove >> print
    """,
    // built-ins, standard functions, cases and generic functions as values:
    // wrapped for the type they are used as, printed as the VM prints them
    """
    use std.lists
    fn first[T](xs: [T]): T { xs >> get(0) >> expect("empty") }
    enum Shape { Circle(radius: int), Empty }
    [1, 2] >> lists.map(print) -> _
    ["ccc", "a", "bb"] >> lists.sort_by(length) >> print
    ["ab", "c"] >> lists.map(std.strings.chars) >> print
    [[3, 1], [2]] >> lists.map(first) >> print
    [1, 2] >> lists.map(Ok) >> print
    [1, 2] >> lists.map(Circle) >> print
    [" a ", "b "] >> lists.map(std.strings.trim) >> print
    print >> print
    std.lists.max >> print
    std.math.max >> print
    (print == print) >> print
    first >> print
    """,
    // an empty list whose items nothing tells: its first item is none
    "use std.lists\n[] >> lists.first >> print\n([] >> get_or(0, 7)) >> print",
    "[:] >> set([\"a\": print], 1)",
    "\"x\" >> print\n[print] >> Set >> print",
    "assert_eq([1], [2])",
    // an error in the standard library's code, at the program's call into
    // it, also a call in tail position and one through a callback
    "\"x\" >> print\n5 >> std.math.clamp(10, 0) >> print",
    "fn f(xs: [int]): [[int]] {\n  xs >> std.lists.chunks(0)\n}\nf([1]) >> print",
    "[1, 2] >> std.lists.map(fn(x) { [x] >> std.lists.take(-x) }) >> print",
    "\"x\" >> int >> print",
    "\"a b\" >> std.strings.split(\"\") >> print",
    "(0.0 / 0.0) >> int >> print",
    // the runtime checks the VM makes: a key a map literal already holds
    // when its keys are only known as it runs (naming the one written
    // first), an exit code past 32 bits, digits too large for a float
    "\"before\" >> print\n\"a\" -> k\n[k: 1, \"a\": 2] >> print",
    "[0.0: \"a\", -0.0: \"b\"] >> print",
    "2 -> two\n[[1, two]: 1, [1, 2]: 2] >> print",
    "\"before\" >> print\n4294967296 >> exit",
    "-2147483648 >> exit",
    "\"1e999\" >> float >> print",
    "\"1e999\" >> parse_float >> print\n\"1e308\" >> float >> print\n\"-inf\" >> float >> print",
    // dbg called from the library's code: at the end of the program's call
    "[1, 2] >> std.lists.map(dbg) >> print",
    // ranges read by index, as get, get_or and last do
    "((10..13) >> get(2)) >> print\n(5..1) >> get(0) >> print\n((5000000000..5000000003) >> get(2) ?? 0) >> print\n"
    + "(10..13) >> get_or(-1, 0) >> print\n(10..13) >> get_or(1, 0) >> print\n(1..4) >> last >> print\n"
    + "(3..3) >> last >> print\n(-5..-2) >> last >> print",
    // generic built-ins, functions and cases as values: their types from how
    // the value is used
    """
    use std.lists
    fn twice[T](x: T): [T] { [x, x] }
    print -> p
    "via a variable" >> p
    std.lists.sort -> order
    [2, 1] >> order >> print
    dbg -> show
    7 >> show >> print
    twice -> t
    "a" >> t >> print
    Err -> fail
    "no" >> fail >> print
    (Ok == Ok) >> print
    [:] >> set("say", print) -> actions
    actions >> get("say") -> say
    if say != none { say("hi") }
    """,
    // a Number nothing tells is an int; an item of a list nothing types is
    // never there
    "fn total[T: Number](xs: [T]): T {\n  zero() -> mut sum: T\n  xs >> for x { sum + x => sum }\n  sum\n}\n"
    + "[] -> mut empty\nempty >> total >> print\n[] >> std.lists.sum >> print",
    "\"before\" >> print\n[] >> get(0) >> expect(\"the input is empty\") >> print",
    // fan-out: the value worked out once
    """
    use std.lists
    fn noisy(): [int] {
      "computed" >> print
      [5, 2, 9]
    }
    fn sub(a: int, b: int): int { a - b }
    noisy() >> (lists.min, lists.max, lists.sum, length, then xs { xs >> length > 2 }) -> (low, high, total, n, many)
    "{low ?? 0} {high ?? 0} {total} {n} {many}" >> print
    3 >> (sub(9, _), sub(_, 2)) >> print
    """,
    // lists and maps as ones of a wider type
    "[[1], [1, none]] -> x\nx >> print\n[[\"a\": 1], [\"b\": none]] -> y\ny >> print",
    // generic local functions: a copy per set of types they are used with,
    // as a value too, copying what they use from around them
    """
    fn outer[T](x: T, tag: string): [T] {
      fn pair[U](a: U, b: U): [U] { [a, b] }
      fn tagged[U](a: U): string { "{tag}:{a}" }
      pair("s", "t") >> print
      x >> tagged >> print
      [1, 2] >> std.lists.flat_map(fn(n: int): [int] { pair(n, n) }) >> print
      ["a"] >> std.lists.map(tagged) >> print
      pair(x, x)
    }
    outer(1, "one") >> print
    outer("b", "two") >> print
    """,
    // a function as one of a wider type, wrapped
    "fn apply(f: fn(none): int?): int? { f(none) }\nfn(v: int?) { (v ?? 5) + 1 } -> g\napply(g) >> print\ng >> print\n"
    + "[\"a\": none] >> std.maps.map_values(fn(v: int?) { v }) >> print",
    // a trait's function in parentheses, called on the spot
    "trait Show { fn show(v: Self): string }\nimpl Show for int { fn show(n: int): string { \"#{n}\" } }\n"
    + "(show)(1) >> print",
    // map keys and set items of a type with a hand-written order: kept
    // apart when the order finds them as large, by their fields, as on the VM
    """
    struct Job { priority: int, name: string }
    impl Ordered for Job {
      fn compare(a: Job, b: Job): int { compare(a.priority, b.priority) }
    }
    [Job(priority: 2, name: "b"), Job(priority: 1, name: "z"), Job(priority: 2, name: "a")] -> jobs
    jobs >> Set >> length >> print
    jobs >> Set >> std.sets.to_list >> print
    [Job(priority: 2, name: "b"): 1, Job(priority: 2, name: "a"): 2] >> print
    [(Job(priority: 2, name: "b"), 1), (Job(priority: 2, name: "a"), 1)] >> Set >> length >> print
    (Job(priority: 2, name: "b") < Job(priority: 2, name: "a")) >> print
    jobs >> std.lists.sort >> print
    """,
    // values thousands of levels deep, compared, used as keys and printed
    // by the compiler's recursive functions on the program's big stack
    """
    enum L { Nil, Cons(int, L) }
    Nil -> mut xs: L
    0..50000 >> for i { Cons(i, xs) => xs }
    (xs == xs) >> print
    [xs: 1] >> length >> print
    "{xs}" >> slice(0..10) >> print
    """,
    // an Err whose error type nothing tells can't happen, so passing one on
    // is unreachable (it wrote invalid IR)
    """
    fn h(i: int): Result[int, string] {
      Ok(i)? -> v
      Ok(v + 1)
    }
    fn g(i: int): Result[int, string] {
      Ok(i) ?>> then x { x * 2 } ?>> then y { Ok(y + 1) }
    }
    h(2) >> print
    g(2) >> print
    """,
    // push takes the list over: one still read afterwards is copied, one
    // nothing reads again grows in place
    """
    [1] -> a
    a >> push(2) -> b
    b >> push(3) -> c
    a >> print
    b >> print
    c >> print
    fn grow(xs: [int], n: int): [int] {
      if n == 0 { xs } else {
        xs >> push(n) -> more
        grow(more, n - 1)
      }
    }
    grow([], 20000) >> length >> print
    """,
    // `a..` where a range is wanted is a range without an end
    """
    "hello" >> slice(2..) >> print
    [1, 2, 3, 4] >> slice(1..) >> print
    (3..) -> r: range
    r >> print
    "{r} {1..=3}" >> print
    r >> has(1000000) >> print
    """,
    // list patterns: lengths, items from the end, `..rest`, nesting and an
    // optional list
    """
    fn describe(xs: [string]): string {
      xs >> match {
        [] { "empty" }
        [x] { "one: {x}" }
        ["users", id] { "user {id}" }
        [first, ..middle, last] { "{first}..{last} with {middle}" }
      }
    }
    [] >> describe >> print
    ["a"] >> describe >> print
    ["users", "42"] >> describe >> print
    ["a", "b", "c", "d"] >> describe >> print
    fn sum(xs: [int]): int { xs >> match { [] { 0 } [head, ..tail] { head + sum(tail) } } }
    [1, 2, 3, 4] >> sum >> print
    fn last_pair(xs: [[int]]): int { xs >> match { [.., [a, b]] { a * b } _ { 0 } } }
    [[1], [3, 4]] >> last_pair >> print
    [[[1, 2]]] >> get(0) >> match { none { -1 } [[a, ..]] { a } _ { 0 } } >> print
    [] >> get(0) -> nothing: [int]?
    nothing >> match { none { "none" } [] { "empty" } _ { "more" } } >> print
    """,
    // std.log: named loggers with levels from rules, fields of several
    // types, text and JSON lines, written to the output
    """
    use std.log
    use std.log.{Logger}
    "warn,api=debug" >> log.rules_of -> (level, rules)
    Logger(level: level, rules: rules, sink: log.Stdout, time: false) -> root
    root >> log.named("api") >> log.with_fields([log.field("request", 7)]) -> api
    root >> log.log(log.Info, "hidden", [])
    root >> log.log(log.Warn, "careful", [log.field("left", 3)])
    api >> log.log(log.Debug, "cache miss", [log.field("url", "https://x.se/a b"), log.field("ok", true),
      log.field("ms", 1.5), log.field("tags", ["a", "b"])])
    api with(format: log.Json) >> log.log(log.Error, "down", [log.field("status", 503)])
    [log.Debug, log.Error] >> for l { api >> log.enabled(l) } >> print
    """,
    // a generic struct takes the type arguments its values leave open from
    // the type wanted where it is made: a channel made in a generic
    // function and returned in a Store[T] carries T's values, and a
    // generic struct's default is of its type arguments
    """
    use std.tasks
    struct Store[T] { inbox: tasks.Sender[Message[T]] }
    enum Message[T] {
      Put(value: T)
      Get(reply: tasks.Sender[T?])
    }
    fn start[T](scope: tasks.Scope): Store[T] {
      tasks.channel() -> (sender, inbox)
      scope >> tasks.spawn(fn() { inbox >> run }) -> _
      Store(inbox: sender)
    }
    fn run[T](inbox: tasks.Receiver[Message[T]]) {
      none -> mut kept: T?
      inbox >> for message {
        message >> match {
          Put(value) { value => kept }
          Get(reply) { reply >> tasks.send(kept) }
        }
      }
    }
    tasks.scope(fn(scope) {
      scope >> start -> store: Store[string]
      store.inbox >> tasks.send(Put(value: "sunny"))
      store.inbox >> tasks.ask(fn(reply) { Get(reply: reply) }) >> print
      store.inbox >> tasks.close
    }) -> _
    struct Box[T] { item: T?, all: [T] = [] }
    fn empty[T](): Box[T] {
      [] -> none_yet
      Box(item: none, all: none_yet)
    }
    Box(item: none) -> b: Box[int]
    b with(item: 3) >> print
    Box(item: 5) >> print
    empty() -> e: Box[string]
    e with(all: ["a"]) >> print
    """,
    // bounded channels and select: a sender waiting for room, the first
    // ready choice, a closed channel, an after, a select loop in a task,
    // and a message left unread on a top-level channel (freed at the end)
    """
    use std.tasks
    use std.time.durations
    tasks.bounded(2) -> (out, inbox)
    tasks.scope(fn(scope) {
      scope >> tasks.spawn(fn() {
        1..=50 >> for n { out >> tasks.send("item {n}") }
        out >> tasks.close
      }) -> _
      inbox >> for item { item } >> length
    }) >> print
    fn lists(): (tasks.Sender[[int]], tasks.Receiver[[int]]) { tasks.channel() }
    lists() -> (a_out, a_in)
    lists() -> (b_out, b_in)
    b_out >> tasks.send([1, 2])
    tasks.select([
      a_in >> tasks.on(fn(m) { m ?? [] }),
      b_in >> tasks.on(fn(m) { m ?? [0] }),
    ]) >> print
    a_out >> tasks.close
    tasks.select([a_in >> tasks.on(fn(m) { m ?? [-1] })]) >> print
    tasks.select([
      b_in >> tasks.on(fn(_) { "message" }),
      tasks.after(durations.milliseconds(2), fn() { "waited" }),
    ]) >> print
    enum Event { Job(string), Stop }
    tasks.channel() -> (jobs, queue)
    fn stops(): (tasks.Sender[none], tasks.Receiver[none]) { tasks.channel() }
    stops() -> (stop, stopped)
    tasks.scope(fn(scope) {
      scope >> tasks.spawn(fn() {
        [] -> mut done: [string]
        while true {
          tasks.select([
            queue >> tasks.on(fn(job) { if job -> j { Job(j) } else { Stop } }),
            stopped >> tasks.on(fn(_) { Stop }),
          ]) >> match {
            Job(j) { done >> push(j) => done }
            Stop { break }
          }
        }
        done
      }) -> worker
      ["a", "b", "c"] >> for j { jobs >> tasks.send(j) }
      jobs >> tasks.close
      worker >> tasks.wait
    }) >> print
    stop >> tasks.close
    b_out >> tasks.send([3, 4])
    """,
    // a message's type told only after the lambdas reading it: `??` gives
    // what the optional holds, and `then` keeps the optional
    """
    use std.tasks
    tasks.channel() -> (jobs, queue)
    tasks.scope(fn(scope) {
      scope >> tasks.spawn(fn() {
        tasks.select([queue >> tasks.on(fn(job) { job ?? "none" })]) >> print
        tasks.select([queue >> tasks.on(fn(job) { job >> then j { j ?? "gone" } })]) >> print
      }) -> worker
      jobs >> tasks.send("a")
      jobs >> tasks.close
      worker >> tasks.wait
    })
    """,
    // derives for generic types: conditional impls getting their trait's
    // default bodies, Jsonable's (copied once for the type) and plain ones
    """
    use std.json
    struct Article: json.Jsonable { title: string }
    struct Page[T]: json.Jsonable { items: [T], total: int, next: T? = none }
    enum Either[L, R]: json.Jsonable { Left(L), Right(value: R), Neither }
    Page(items: [Article(title: "a")], total: 1) >> json.encode >> print
    Page(items: [Page(items: [1, 2], total: 2)], total: 1) >> json.encode >> print
    [Left(1), Right(value: "r"), Neither] -> eithers: [Either[int, string]]
    eithers >> json.encode -> text
    text >> print
    text >> json.decode -> back: Result[[Either[int, string]], json.JsonError]
    back >> print
    "\{\"items\":[\{\"title\":\"x\"}],\"total\":3}" >> json.decode -> page: Result[Page[Article], json.JsonError]
    page >> print
    "\{\"items\":[\"no\"],\"total\":1}" >> json.decode -> bad: Result[Page[int], json.JsonError]
    bad >> print
    trait Named {
      fn name(_value: Self): string { "thing" }
      fn describe(value: Self): string { "a {value >> name}" }
    }
    struct Wrapper[T]: Named { inner: T }
    impl Named for int { fn name(_value: int): string { "number" } }
    fn twice[T: Named](value: T): string { (value >> describe) ++ ", " ++ (value >> describe) }
    Wrapper(inner: Wrapper(inner: 1)) >> twice >> print
    """,
    // defaults of cases and structs in a type deriving Jsonable, the
    // derive's code naming them in std.json, a struct made there taking its
    // own defaults
    """
    use std.json
    enum Page: json.Jsonable { Home, Single(id: int) }
    struct Inner: json.Jsonable { at: Page = Home, n: int = 2 }
    struct Model: json.Jsonable { page: Page = Single(id: 3), inner: Inner = Inner(), pages: [Page] = [Home] }
    r"{}" >> json.decode -> read: Result[Model, json.JsonError]
    read >> print
    Model() >> json.encode >> print
    """,
    // or-patterns: alternatives at the top and nested, names bound by
    // every alternative (text and lists, so their references are counted),
    // literals in the jump table's place, and none among them
    """
    enum Name { Plain(text: string), Alias(of: string, short: string), Anonymous }
    fn label(n: Name): string {
      n >> match {
        Plain(text: s) | Alias(of: _, short: s) { "name {s}" }
        Anonymous { "nobody" }
      }
    }
    [Plain(text: "ada"), Alias(of: "grace", short: "g"), Anonymous] >> std.lists.map(label) >> print
    fn ends(xs: [string]): string {
      xs >> match {
        ["x", ..rest] | [..rest, "x"] { "x and {rest}" }
        [] | [_] { "short" }
        _ { "other" }
      }
    }
    [["x", "a", "b"], ["a", "b", "x"], [], ["q"], ["a", "b"]] >> std.lists.map(ends) >> print
    fn kind(n: int?): string {
      n >> match {
        none | 0 { "nothing" }
        1 | 2 | 3 { "small" }
        -1 | -2 { "negative" }
        _ { "big" }
      }
    }
    [none, 0, 2, -2, 9] >> std.lists.map(kind) >> print
    fn pair(p: (Name, int)): int {
      p >> match {
        (Plain | Alias, 1 | 2) { 1 }
        (_, n) { n }
      }
    }
    [(Plain(text: "a"), 2), (Anonymous, 1), (Alias(of: "b", short: "c"), 7)] >> std.lists.map(pair) >> print
    """,
    // std.panics.recover: a runtime error inside the work, at any depth,
    // through standard functions, a hand-written order inside sort and a
    // native that fails, is the Err, and everything the frames it left
    // owned is freed
    """
    use std.panics
    struct Card { rank: int }
    impl Ordered for Card {
      fn compare(a: Card, b: Card): int { 100 / (a.rank - b.rank) }
    }
    fn deep(xs: [string], n: int): int {
      xs >> push("level {n}") -> more
      if n == 0 { more >> length >> then l { l / 0 } } else { deep(more, n - 1) }
    }
    fn show(result: Result[int, panics.Panic]): string {
      result >> match { Ok(v) { "ok {v}" } Err(p) { "err {p.message} at {p.line}:{p.column}" } }
    }
    0 -> mut count
    fn bump(): int {
      count + 1 => count
      ["a", "b"] -> words
      words >> std.strings.join(",") >> int
    }
    fn() { deep(["start"], 50) } >> panics.recover >> show >> print
    fn(): int { ["1", "x", "3"] >> std.lists.map(int) >> std.lists.sum } >> panics.recover >> show >> print
    fn(): int { [Card(rank: 1), Card(rank: 1)] >> std.lists.sort >> length } >> panics.recover >> show >> print
    fn(): int {
      fn() { 1 / 0 } >> panics.recover >> show >> print
      7
    } >> panics.recover >> show >> print
    fn() { bump() } >> panics.recover >> show >> print
    count >> print
    [1, 0, 2] >> for n { fn() { 10 / n } >> panics.recover ?? -1 } >> print
    fn(): string {
      ["a": 1] -> m
      m >> get("b") >> expect("no b") >> string
    } >> panics.recover >> match { Ok(s) { s } Err(p) { p.message } } >> print
    fn(): string { "a,b" >> std.strings.split("") >> std.strings.join("-") } >> panics.recover >> match {
      Ok(s) { s }
      Err(p) { p.message }
    } >> print
    fn() { [1] >> assert_eq([2]) } >> panics.recover >> match { Ok(_) { "same" } Err(p) { p.message } } >> print
    "goes on" >> print
    """,
    // an enum value as one of the same enum with other type arguments
    """
    enum Holder[T] { Has(T), Nothing }
    fn first(flag: bool): Result[int?, string] {
      if flag { return Ok(none) }
      Ok(3)
    }
    fn holder(flag: bool): Holder[[int]?] {
      if flag { return Has(none) }
      Has([1, 2])
    }
    fn empty(): Holder[int?] { Nothing }
    first(true) >> print
    first(false) >> print
    holder(true) >> print
    holder(false) >> print
    empty() >> print
    [Ok(none), Ok(1)] -> mixed: [Result[int?, string]]
    mixed >> print
    """,
    // bytes: made, counted, read, sliced, joined, looped over, compared,
    // keys, printed, a struct's default, and std.binary
    """
    use std.binary
    struct Packet { kind: int, data: bytes = bytes([1, 2]) }
    "hé!" >> bytes -> b
    b >> print
    [b >> length, b >> get(1) ?? -1] >> print
    b >> get(9) >> print
    b >> slice(1..3) >> print
    (b ++ ([0, 255] >> bytes)) >> print
    b >> for x { x + 1 } >> print
    [(b == ("hé!" >> bytes)), ([1] >> bytes) < ([1, 0] >> bytes)] >> print
    [[2] >> bytes, [1] >> bytes] >> std.lists.sort >> print
    [([1] >> bytes): "one"] >> get([1] >> bytes) >> print
    Packet(kind: 3) >> print
    b >> binary.to_text >> print
    [255] >> bytes >> binary.to_text >> print
    b >> binary.to_list >> print
    b >> binary.to_hex >> binary.from_hex >> print
    "zz" >> binary.from_hex >> print
    b >> binary.index_of("!" >> bytes) >> print
    [b >> binary.starts_with("h" >> bytes), b >> binary.ends_with("h" >> bytes)] >> print
    "{[7] >> bytes}" >> print
    """,
    // JSON derived for structs and enums, through every kind of field, and
    // the URL helpers.
    """
    use std.http
    use std.json
    use std.json.Jsonable

    enum Color: Jsonable { Red, Green }
    enum Shape: json.Jsonable { Circle(radius: float), Pair(int, string?), Empty }
    struct Inner: Jsonable { tag: string }
    struct User: Jsonable {
      id: int
      name: string
      email: string? = none
      nick: string?
      tags: [string] = []
      scores: [string: int] = [:]
      color: Color
      shapes: [Shape] = []
      point: (int, bool)?
      inner: [Inner?] = []
      seen: Set[int]?
    }

    User(id: 1, name: "Ada", nick: none, color: Green, point: (3, true), tags: ["x"], scores: ["a": 2],
      shapes: [Circle(radius: 1.5), Pair(2, none), Empty], inner: [Inner(tag: "t"), none], seen: Set([2, 1])) -> ada
    ada >> json.encode -> text
    text >> print
    text >> json.decode -> back: Result[User, json.JsonError]
    (back == Ok(ada)) >> print
    [ada, ada with(id: 2)] >> json.encode >> json.decode -> both: Result[[User], json.JsonError]
    (both ?>> length) >> print
    "\{\"id\": 2, \"name\": \"Bo\", \"color\": \"Red\"}" >> json.decode -> bo: Result[User, json.JsonError]
    bo >> print
    "\{\"id\": 2, \"name\": \"Bo\", \"color\": \"Blue\"}" >> json.decode -> blue: Result[User, json.JsonError]
    blue >> print
    "[\{\"id\": 1, \"name\": 5}]" >> json.decode -> wrong: Result[[User], json.JsonError]
    wrong >> print
    "\{\"type\": \"Pair\", \"values\": [1]}" >> json.decode -> short: Result[Shape, json.JsonError]
    short >> print
    ["q": "a b", "x": "é&="] >> http.query >> print
    """,
    // std.http's router: the most specific route, params, 404 and 405
    """
    use std.http
    use std.http.{Method, Request, Response}

    fn show(name: string): fn(Request): Response {
      fn(request) { "{name} {request.params}" >> http.text }
    }

    http.router()
      >> http.route("/*path", show("rest"))
      >> http.route("GET /users/:id", show("user"))
      >> http.route("GET /users/me", show("me"))
      >> http.route("POST /users", show("add"))
      -> app
    [(Get, "/users/me"), (Get, "/users/42"), (Get, "/a/b%20c"), (Delete, "/users"), (Get, "/users/1/2")] >> for (method, target) {
      http.request(method, target) >> http.dispatch(app) -> response
      response.body >> std.binary.to_text ?? "" -> body
      "{response.status} {response.headers} {body}" >> print
    }
    """,
    // comptime parameters: a copy per value, reflection on a function given,
    // the function called through the parameter, a plain value deciding ifs
    """
    use std.reflect
    fn describe[F](comptime handler: F): string {
      reflect.parameters(handler) >> for p { "{p.name}: {reflect.name(p.type)}" } -> parts
      "{reflect.name(handler)}({parts >> std.strings.join(", ")})"
    }
    fn call_twice[F](comptime label: string, comptime f: F, n: int): string {
      if label == "loud" { "{f(f(n))}!" } else { "{f(f(n))}" }
    }
    fn get_user(id: int, name: string): string { "user {id} {name}" }
    fn inc(n: int): int { n + 1 }
    fn dbl(n: int): int { n * 2 }
    describe(get_user) >> print
    describe(inc) >> print
    call_twice("loud", inc, 1) >> print
    call_twice("quiet", dbl, 3) >> print
    call_twice("loud", dbl, 5) >> print
    """,
    // std.http's tools for handlers: bodies, typed params, cookies, cors
    """
    use std.http
    use std.http.{Request, Response, Cookie}
    use std.json
    struct User: json.Jsonable { name: string, age: int }
    fn create(request: Request): Result[Response, Response] {
      request >> http.body_json? -> user: User
      request >> http.query_int("page")? ?? 1 -> page
      request >> http.cookies -> jar
      Ok("{user.name} {user.age} {page} {jar}" >> http.text >> http.with_cookie(Cookie(name: "id", value: "7", max_age: 60)))
    }
    fn answer(request: Request): Response { request >> create >> http.either }
    answer >> http.cors(["*"]) -> app
    fn sent(r: Response): string { r >> http.written >> std.binary.to_text ?? "" }
    http.request(http.Post, "/?page=2") with(body: "\{\"name\": \"Ada\", \"age\": 3}" >> bytes,
      headers: ["cookie": "a=1; b=2", "origin": "https://x.example"]) >> app >> sent >> print
    http.request(http.Post, "/?page=x") with(body: "\{\"name\": \"Ada\", \"age\": 3}" >> bytes) >> app >> sent >> print
    http.request(http.Post, "/") with(body: "a=1&b=x+y%21" >> bytes) >> http.body_form >> print
    """,
    // json.Names styling a whole type's names, both ways
    """
    use std.json
    @json.Names(cases: json.Snake)
    enum Code: json.Jsonable { InvalidRequest, @json.Key(name: "gone!") Gone, HTTPError }
    @json.Names(fields: json.Camel, cases: json.Kebab)
    enum Shape: json.Jsonable { BigRect(width_px: int, height_px: int) }
    @json.Names(fields: json.Pascal)
    struct ApiError: json.Jsonable { code: Code, error_message: string, shape: Shape }
    ApiError(code: HTTPError, error_message: "bad", shape: BigRect(width_px: 3, height_px: 4)) >> json.encode -> text
    text >> print
    text >> json.decode -> back: Result[ApiError, json.JsonError]
    back >> print
    [InvalidRequest, Gone] >> json.encode >> print
    "my_field_name" >> json.styled(json.Upper) >> print
    """,
    // a binding if taking a tuple apart, nested and with `_`, in an else chain
    """
    fn find(m: [int: (int, (string, bool))], k: int): string {
      if m >> get(k) -> (n, (s, _)) {
        "{n} {s}"
      } else m >> get(k + 1) -> (n, _) {
        "next {n}"
      } else {
        "none"
      }
    }
    [1: (2, ("x", true)), 5: (6, ("y", false))] -> m
    [1, 4, 9] >> for k { m >> find(k) >> print }
    """,
    // conditional impls: one for every list, optional and map of a trait's
    // types, json's among them
    """
    trait Show { fn show(value: Self): string }
    impl Show for int { fn show(n: int): string { "#{n}" } }
    impl[T: Show] Show for [T] {
      fn show(items: [T]): string { "[" ++ (items >> std.lists.map(fn(i: T): string { i >> show }) >> std.strings.join(", ")) ++ "]" }
    }
    impl[T: Show] Show for T? {
      fn show(value: T?): string { if value -> v { "some " ++ (v >> show) } else { "nothing" } }
    }
    fn twice[T: Show](x: T): string { (x >> show) ++ " " ++ (x >> show) }
    [1, 2] >> show >> print
    [[1], [2, 3]] >> show >> print
    [[1, 2]] >> twice >> print
    5 -> some: int?
    [some, none] >> show >> print
    """,
    """
    use std.json
    struct Point: json.Jsonable { x: int, y: int }
    ["articles": [Point(x: 1, y: 2)]] >> json.encode >> print
    (1, "a", true) >> json.encode >> print
    "[1, null, 3]" >> json.decode -> optionals: Result[[int?], json.JsonError]
    optionals >> print
    "\{\"a\": [1, 2]}" >> json.decode -> nested: Result[[string: [int]], json.JsonError]
    nested >> print
    "[1, \"x\"]" >> json.decode -> bad: Result[[int], json.JsonError]
    bad >> print
    """,
    // values worked out while compiling, as constants
    """
    use std.lists
    fn fib(n: int): int { if n < 2 { n } else { fib(n - 1) + fib(n - 2) } }
    enum Kind { Small, Big(int) }
    struct P { x: int, tags: [string], kind: Kind? }
    comptime fib(20) -> answer
    comptime 1..10 >> for n { if n % 3 == 0 { n } } -> threes
    comptime ["a": [1, 2], "b": []] -> table
    comptime ((1, "x"), [2, 1] >> Set, 2..5, 2.5, none) -> mixed
    comptime [P(x: 1, tags: ["t"], kind: Big(answer)), P(x: 2, tags: [], kind: none)] -> ps
    answer >> print
    threes >> print
    table >> print
    mixed >> print
    ps >> print
    (comptime fib(5)) + 3 >> print
    fn adder(k: int): fn(int): int { fn(x: int): int { x + k } }
    struct Op { name: string, run: fn(int): int }
    comptime [Op(name: "fib", run: fib), Op(name: "add", run: adder(answer))] -> ops
    ops >> for op { "{op.name}: {10 >> op.run}" } >> print
    comptime [104, 105, 0, 255] >> bytes -> data
    comptime ([1, 2] >> bytes, ["k": "é" >> bytes]) -> shaped
    data >> print
    shaped >> print
    std.project.configuration() >> print
    """,
    // generic code taking a T? apart, copied for none as T, where T? is just none
    """
    fn describe[T](items: [T]): string {
      if items >> get(0) -> item { "found {item}" } else { "empty" }
    }
    fn fallback[T](items: [T], other: T): T { items >> get(0) ?? other }
    fn piped[T](items: [T]): string? { items >> get(0) ?>> then x { "got {x}" } }
    fn early[T](items: [T]): T? {
      items >> get(0)? -> x
      x
    }
    fn matched[T](items: [T]): string {
      items >> get(0) >> match {
        none { "nothing" }
        v { "something: {v}" }
      }
    }
    [none] >> describe >> print
    [1] >> describe >> print
    [none] >> fallback(none) >> print
    [none] >> piped >> print
    [2] >> piped >> print
    [none] >> early >> print
    [none] >> matched >> print
    [3] >> matched >> print
    """,
    // functions copied per type, reading the type's fields and attributes
    """
    use std.reflect
    use std.strings
    struct NotBlank {}
    struct Range { min: int = 0, max: int = 100 }
    fn check[T](value: T): [string] {
      [] -> mut problems: [string]
      reflect.fields(T) >> for field {
        if field >> reflect.has(NotBlank) {
          if (value >> reflect.get(field) >> strings.trim) == "" { problems >> push("{field.name} is blank") => problems }
        }
        if field >> reflect.attribute(Range) -> range {
          value >> reflect.get(field) -> v
          if v < range.min || v > range.max { problems >> push("{field.name} out of {range.min}..{range.max}") => problems }
        }
      }
      problems
    }
    fn describe[T](value: T): string {
      reflect.fields(T) >> for field { "{field.name}={value >> reflect.get(field)}" } -> parts
      "{reflect.name(T)}({parts >> strings.join(", ")})"
    }
    struct SignUp { @NotBlank name: string, @Range(min: 13) age: int }
    struct Login { @NotBlank user: string }
    SignUp(name: " ", age: 9) >> check >> print
    Login(user: "x") >> check >> print
    SignUp(name: "Ada", age: 36) >> describe >> print
    fn small[T](value: T): [int] {
      reflect.fields(T) >> for field {
        value >> reflect.get(field) -> v
        if v > 20 { continue }
        if v < 0 { break }
        v
      }
    }
    struct Three { a: int, b: int, c: int }
    Three(a: 1, b: 30, c: 3) >> small >> print
    Three(a: 1, b: -1, c: 3) >> small >> print
    """,
    // reading functions', parameters' and cases' attributes while compiling
    """
    use std.reflect
    struct Route { path: string }
    struct Label { text: string }
    @Route(path: "/a")
    fn a(x: int): int { x + 1 }
    @Route(path: "/b")
    fn b(x: int): int { x * 10 }
    fn call(path: string, x: int): int? {
      [a, b] >> for f {
        reflect.attribute(f, Route) -> route
        if path == route.path { return f(x) }
      }
      none
    }
    enum Size { @Label(text: "tiny") Small, Large }
    fn labels[T](_value: T): [string] {
      reflect.cases(T) >> for c { if c >> reflect.attribute(Label) -> l { l.text } else { c.name } }
    }
    "/b" >> call(4) >> print
    "/c" >> call(4) >> print
    Small >> labels >> print
    [call] >> print
    """,
    // a trait derived through default bodies that read Self while compiling
    DerivedTraitTests.Show.Replace("pub ", "") + """
    struct User: Show { name: string, @Hide password: string, tries: int = 0 }
    enum Shape: Show { Dot, Circle(int), Rect(w: int, h: int) }
    User(name: "ada", password: "x", tries: 3) -> u
    u >> show >> print
    u >> reset >> print
    Rect(w: 2, h: 3) >> show >> print
    Dot >> show >> print
    """,
    // JSON keys renamed, fields left out at their defaults or skipped
    """
    use std.json
    enum Status: json.Jsonable { @json.Key(name: "active") Active, Banned }
    struct User: json.Jsonable {
      @json.Key(name: "userName") user_name: string
      @json.Key(omit_default: true) message: string? = none
      @json.Key(omit_default: true) tries: int = 0
      @json.Key(skip: true) password_hash: string = ""
      status: Status
    }
    User(user_name: "ada", password_hash: "secret", status: Active) >> json.encode >> print
    User(user_name: "bob", message: "hi", tries: 3, status: Banned) -> full
    full >> json.encode >> json.decode -> again: Result[User, json.JsonError]
    again >> print
    """,
    // structs copying in each other's fields, and spreads making them
    """
    use std.json
    struct Article: json.Jsonable { id: string, title: string, body: string = "", tags: [string] = [] }
    struct View: json.Jsonable { ..Article without(body), author: string? = none }
    fn made(): Article { Article(id: "m", title: "made", tags: ["x"]) }
    Article(id: "a", title: "t", body: "long", tags: ["a", "b"]) -> article
    View(..article without(body), author: "S") -> view
    view >> print
    view >> json.encode >> print
    Article(..view without(author)) >> print
    View(..made() without(body)) >> print
    fn shift(v: View): fn(string): View { fn(t) { View(..v, title: t) } }
    view >> shift -> retitle
    "new" >> retitle >> print
    """,
    // Self in an impl's body, and lambdas in a list typed from where it goes
    """
    use std.lists
    trait Includes { fn relations(): [(string, fn(Self): Self)] }
    struct Post { title: string, likes: int? = none }
    impl Includes for Post {
      fn relations(): [(string, fn(Self): Self)] {
        fn bump(p: Self): Self { p with(likes: (p.likes ?? 0) + 1) }
        [("likes", fn(p) { p with(likes: 3) }), ("bump", bump)]
      }
    }
    fn apply[V: Includes](view: V, name: string): V {
      relations() -> known: [(string, fn(V): V)]
      known >> lists.find(fn(r) { r.0 == name }) ?>> then r { view >> r.1 } ?? view
    }
    Post(title: "a") >> apply("likes") >> apply("bump") >> print
    [1: fn(n) { n + 1 }] -> table: [int: fn(int): int]
    table >> get(1) ?? fn(n: int): int { n } -> step
    5 >> step >> print
    """,
    // tasks: results copied back, globals frozen, channels, failures,
    // cancelling, timeouts and deadlocks
    """
    use std.tasks
    struct Point { x: int, y: int }
    enum Shape { Circle(int), Rect(Point, Point), Dot }
    [1, 2, 3, 4] >> tasks.map(fn(n: int): int { n * n }) >> print
    tasks.both(fn() { "left {1 + 1}" }, fn() { [1, 2, 3] >> std.lists.map(fn(n: int): int { n * 10 }) }) -> (a, b)
    "{a} {b}" >> print
    [10, 20, 30] -> base
    fn add(n: int): [int] { base >> std.lists.map(fn(b: int): int { b + n }) }
    [1, 2, 3, 4, 5, 6] >> tasks.map(add) >> print
    fn shapes(n: int): Shape { if n == 0 { Dot } else { if n == 1 { Circle(n) } else { Rect(Point(x: n, y: 0), Point(x: 0, y: n)) } } }
    [0, 1, 2] >> tasks.map(shapes) >> print
    ["x", "yy"] >> tasks.map(fn(w: string): (string, int) { (w ++ "!", w >> length) }) >> print
    [1, 2, 3] >> tasks.map(fn(n: int): [int] { [1, 2] >> tasks.map(fn(m: int): int { n * m }) }) >> print
    """,
    """
    use std.tasks
    struct Point { x: int, y: int }
    tasks.channel() -> (tx, rx)
    tasks.scope(fn(s: tasks.Scope) {
      s >> tasks.spawn(fn() {
        1..=3 >> for i { tx >> tasks.send(Point(x: i, y: i * i)) }
        tx >> tasks.close
      }) -> _
      rx >> tasks.messages >> for m { m >> print }
    })
    enum Counter { Hit, Count(reply: tasks.Sender[int]) }
    fn counter(inbox: tasks.Receiver[Counter]) {
      0 -> mut hits
      inbox >> tasks.messages >> for message {
        message >> match {
          Hit { hits + 1 => hits }
          Count(reply) { reply >> tasks.send(hits) }
        }
      }
    }
    tasks.channel() -> (to_counter, inbox)
    tasks.scope(fn(s: tasks.Scope) {
      s >> tasks.spawn(fn() { inbox >> counter }) -> _
      1..=5 >> for _ { to_counter >> tasks.send(Hit) }
      to_counter >> tasks.ask(fn(reply: tasks.Sender[int]): Counter { Count(reply: reply) }) -> hits
      "visits: {hits}" >> print
      to_counter >> tasks.close
    })
    tasks.channel() -> (jobs, queue)
    tasks.channel() -> (results, done)
    tasks.scope(fn(s: tasks.Scope) {
      1..=3 >> for _ {
        s >> tasks.spawn(fn() { queue >> tasks.messages >> for job { results >> tasks.send(job * 2) } }) -> _
      }
      1..=100 >> for n { jobs >> tasks.send(n) }
      jobs >> tasks.close
      1..=100 >> for _ { done >> tasks.receive ?? 0 } >> std.lists.sum >> print
    })
    """,
    // std.reflect in top-level code
    """
    use std.reflect
    struct NotBlank {}
    struct User { @NotBlank name: string, age: int = 0 }
    enum Shape { Dot, Circle(radius: int) }
    reflect.name(User) >> print
    User(name: "Ada", age: 36) -> ada
    reflect.fields(User) >> for field { "{field.name} = {ada >> reflect.get(field)}" } >> print
    reflect.cases(Shape) >> for c { c.name } >> print
    reflect.fields(User) >> for field {
      if field >> reflect.has(NotBlank) { "{field.name} must not be blank" >> print }
    }
    """,
    // a for over a receiver
    """
    use std.tasks
    tasks.channel() -> (jobs, inbox)
    tasks.scope(fn(scope) {
      scope >> tasks.spawn(fn() { inbox >> for n { n * 10 } }) -> worker
      1..=3 >> for n { jobs >> tasks.send(n) }
      jobs >> tasks.close
      worker >> tasks.wait
    }) >> print
    tasks.channel() -> (out, letters)
    ["a", "b", "c", "d"] >> for l { out >> tasks.send(l) }
    out >> tasks.close
    letters >> for l {
      if l == "b" { continue }
      if l == "d" { break }
      l >> print
    }
    """,
    // tasks.ask with nothing written on its lambda: `T` comes from the case
    // the reply channel goes into
    """
    use std.tasks
    enum Counter { Hit, Count(reply: tasks.Sender[int]) }
    tasks.channel() -> (counter, inbox)
    tasks.scope(fn(scope) {
      scope >> tasks.spawn(fn() {
        0 -> mut hits
        inbox >> tasks.messages >> for message {
          message >> match {
            Hit { hits + 1 => hits }
            Count(reply) { reply >> tasks.send(hits) }
          }
        }
      }) -> _
      1..=3 >> for _ { counter >> tasks.send(Hit) }
      counter >> tasks.ask(fn(reply) { Count(reply: reply) }) -> seen
      counter >> tasks.close
      seen
    }) >> print
    """,
    """
    use std.tasks
    use std.time.durations
    use std.panics
    fn boom(n: int): int { 10 / n }
    panics.recover(fn() { [1, 0, 2] >> tasks.map(boom) }) >> print
    tasks.timeout(durations.milliseconds(30), fn(): int {
      durations.seconds(30) >> durations.sleep
      1
    }) >> print
    tasks.timeout(durations.seconds(5), fn() { 42 }) >> print
    fn stuck(): int? {
      tasks.channel() -> (t, r)
      t >> tasks.send(1)
      r >> tasks.receive
      r >> tasks.receive
    }
    panics.recover(stuck) >> print
    fn waits(r: tasks.Receiver[int]): int { r >> tasks.receive ?? 0 }
    tasks.channel() -> (never, waiting)
    panics.recover(fn() { tasks.both(fn() { waiting >> waits }, fn() { 1 / 0 }) }) >> match {
      Ok(_) { "ok" }
      Err(p) { p.message }
    } >> print
    never >> tasks.close
    """,
    """
    use std.tasks
    fn boom(n: int): int { 10 / n }
    "before" >> print
    [1, 0] >> tasks.map(boom) >> print
    "never" >> print
    """,
  };

  // Recursion that isn't in tail position, past what the stack holds: a
  // runtime error at a call, as on the VM (whose column is wherever its
  // stack ran out), not a crash.
  [Theory]
  [InlineData("fn f(n: int): int { 1 + f(n + 1) }\nf(0) >> print")]
  [InlineData("fn f(n: int): int { 1 + ([n] >> std.lists.map(fn(x: int): int { f(x + 1) }) >> get(0) ?? 0) }\nf(0) >> print")]
  public void AStackOverflow_IsARuntimeError(string source)
  {
    var path = Path.Combine(_folder, "deep.fors");
    var emitted = Pipeline.EmitLlvm(source, path);
    Assert.Empty(emitted.Diagnostics);
    if (!ToolsAreThere(RuntimeFunctionsCalled(emitted.Text)))
    {
      return;
    }

    var ir = Path.Combine(_folder, "deep.ll");
    var executable = NativeBuild.ExecutableName(Path.Combine(_folder, "deep"));
    File.WriteAllText(ir, emitted.Text);
    Assert.True(NativeBuild.TryLink(ir, executable, out var error), error);

    var (exitCode, output, errors) = Execute(executable);

    Assert.Equal(1, exitCode);
    Assert.Equal("", output);
    Assert.Matches(@"^.*deep\.fors:1:\d+: error: stack overflow\n$", errors);
  }

  // `fors run` (natively) shows a program's warnings and errors as
  // `fors run` does on the VM: the warnings first.
  [Fact]
  public void RunningNatively_ShowsWarningsAndErrorsAsTheVmsRunDoes()
  {
    if (!ToolsAreThere())
    {
      return;
    }

    File.WriteAllText(InFolder("both.fors"), "1 -> unused\nundefined_name >> print\n2 -> also_unused\n");
    var cli = typeof(Fors.Cli.Commands.ForsCommand).Assembly.Location;
    var vm = Execute("dotnet", cli, "run", "--vm", "--error-format", "short", InFolder("both.fors"));
    var native = Execute("dotnet", cli, "run", "--error-format", "short", InFolder("both.fors"));

    Assert.Contains("warning: 'unused' is never used", vm.Errors);
    Assert.Equal(vm, native);
  }

  [Theory]
  [MemberData(nameof(Programs))]
  public void AProgram_PrintsWhatTheVmPrints(string source) => AssertPrintsWhatTheVmPrints(source, debug: false);

  // Built as `fors build` builds by default, with debug information (which
  // clang checks, as it is written for every function and variable) and
  // unoptimized, in parts compiled side by side, as a large program is
  // (see LlvmSplitter): the same.
  [Theory]
  [MemberData(nameof(Programs))]
  public void AProgram_WithDebugInformation_PrintsWhatTheVmPrints(string source) =>
    AssertPrintsWhatTheVmPrints(source, debug: true);

  private void AssertPrintsWhatTheVmPrints(string source, bool debug)
  {
    var path = Path.Combine(_folder, "program.fors");
    File.WriteAllText(path, source);
    var emitted = Pipeline.EmitLlvm(source, path, debugInfo: debug);
    Assert.Empty(emitted.Diagnostics);
    if (!ToolsAreThere(RuntimeFunctionsCalled(emitted.Text)))
    {
      return;
    }

    var ir = Path.Combine(_folder, "program.ll");
    var executable = NativeBuild.ExecutableName(Path.Combine(_folder, "program"));
    File.WriteAllText(ir, emitted.Text);
    Assert.True(NativeBuild.TryLink(ir, executable, out var error,
      debug ? NativeConfiguration.Debug : NativeConfiguration.Release, parts: debug ? 3 : 1), error);

    var vmOutput = new StringWriter { NewLine = "\n" };
    var vmDebug = new StringWriter { NewLine = "\n" };
    int? vmExit = null;
    var vmErrors = Pipeline.Run(source, vmOutput, vmDebug, path: path, exited: code => vmExit = code);
    var (exitCode, output, errors) = Execute(executable);

    AssertSameOutput(vmOutput.ToString(), output, exitCode, errors);
    var vmError = vmErrors.Select(e => $"{path}:{e.Span.Start.Line}:{e.Span.Start.Column}: error: {e.Message}\n");
    Assert.Equal(vmDebug + string.Concat(vmError), errors);
    Assert.Equal(ExitStatus(vmExit ?? (vmErrors.Count == 0 ? 0 : 1)), exitCode);
  }

  // A program of 40 functions, the 20th's body as given, on its line, and
  // a main calling each.
  private static string ManyFunctions(string twentieth) =>
    string.Concat(Enumerable.Range(0, 40).Select(i =>
      $"fn f{i}(x: int): string {{ {(i == 20 ? twentieth : $"\"f{i} \" ++ (x >> string)")} }}\n"))
    + string.Concat(Enumerable.Range(0, 40).Select(i => $"f{i}({i}) >> print\n"));

  // Split as a large program is (see LlvmSplitter): a function changed,
  // with a literal of its own now, changes its part and no other, though
  // what the emitter numbers (temporaries, constants, metadata) is
  // numbered differently after it.
  [Fact]
  public void AChangedFunction_ChangesItsPartAndNoOther()
  {
    var path = Path.Combine(_folder, "program.fors");
    var before = LlvmSplitter.Split(Pipeline.EmitLlvm(ManyFunctions("\"f20 \" ++ (x >> string)"), path,
      debugInfo: true).Text, 2048);
    var after = LlvmSplitter.Split(Pipeline.EmitLlvm(ManyFunctions("\"changed \" ++ (x * 2 >> string) ++ \"!\""),
      path, debugInfo: true).Text, 2048);

    Assert.True(before.Count > 5, $"{before.Count} parts");
    Assert.Equal(before.Count, after.Count);
    Assert.Contains("c\"changed \"", Assert.Single(after.Except(before)));
  }

  // A build in parts keeps each part's object file, and the next compiles
  // only the parts whose IR changed: the executable is as it would be.
  [Fact]
  public void ABuildInParts_CompilesOnlyThePartsThatChanged()
  {
    var path = Path.Combine(_folder, "program.fors");
    var ir = Path.Combine(_folder, "program.ll");
    var executable = NativeBuild.ExecutableName(Path.Combine(_folder, "program"));
    var emitted = Pipeline.EmitLlvm(ManyFunctions("\"f20 \" ++ (x >> string)"), path, debugInfo: true);
    if (!ToolsAreThere(RuntimeFunctionsCalled(emitted.Text)))
    {
      return;
    }

    File.WriteAllText(ir, emitted.Text);
    Assert.True(NativeBuild.TryLink(ir, executable, out var error, NativeConfiguration.Debug, partSize: 2048), error);
    var objects = Path.Combine(_folder, "program.parts");
    var first = Directory.GetFiles(objects, "*.o").ToDictionary(f => f, File.GetLastWriteTimeUtc);
    Assert.Contains("f20 20\n", Execute(executable).Output);

    File.WriteAllText(ir, Pipeline.EmitLlvm(ManyFunctions("\"changed \" ++ (x * 2 >> string)"), path,
      debugInfo: true).Text);
    Assert.True(NativeBuild.TryLink(ir, executable, out error, NativeConfiguration.Debug, partSize: 2048), error);
    var second = Directory.GetFiles(objects, "*.o");
    Assert.Equal(first.Count, second.Length);
    Assert.Single(second.Except(first.Keys));
    Assert.All(second.Intersect(first.Keys), kept => Assert.Equal(first[kept], File.GetLastWriteTimeUtc(kept)));
    var (exitCode, output, _) = Execute(executable);
    Assert.Equal(0, exitCode);
    Assert.Contains("f19 19\nchanged 40\nf21 21\n", output);
  }

  // Traced, natively and on the VM: the same output, and the same trace.
  // Not for programs whose trace shows what differs from run to run (tasks
  // running side by side natively, a server's port, a database's number,
  // random bytes, the time), nor a lazy sequence, whose pull function the
  // VM has built in and the native backend compiles from Fors, so they name
  // it differently.
  [Theory]
  [MemberData(nameof(Programs))]
  public void AProgram_TracesWhatTheVmTraces(string source)
  {
    string[] differing = ["std.tasks", "std.http", "std.sqlite", "random", "std.io.files", "std.seqs", "1.."];
    if (differing.Any(source.Contains))
    {
      return;
    }

    var path = Path.Combine(_folder, "program.fors");
    File.WriteAllText(path, source);
    var emitted = Pipeline.EmitLlvm(source, path, trace: true);
    Assert.Empty(emitted.Diagnostics);
    if (!ToolsAreThere(RuntimeFunctionsCalled(emitted.Text)))
    {
      return;
    }

    var ir = Path.Combine(_folder, "program.ll");
    var executable = NativeBuild.ExecutableName(Path.Combine(_folder, "program"));
    File.WriteAllText(ir, emitted.Text);
    Assert.True(NativeBuild.TryLink(ir, executable, out var error), error);

    var vmOutput = new StringWriter { NewLine = "\n" };
    var vmDebug = new StringWriter { NewLine = "\n" };
    var vmErrors = Pipeline.Run(source, vmOutput, vmDebug, path: path, trace: true);
    var (exitCode, output, errors) = Execute(executable);

    AssertSameOutput(vmOutput.ToString(), output, exitCode, errors);
    var vmError = vmErrors.Select(e => $"{path}:{e.Span.Start.Line}:{e.Span.Start.Column}: error: {e.Message}\n");
    Assert.Equal(vmDebug + string.Concat(vmError), errors);
  }

  // The program's output must be the VM's. When it isn't, the failure also
  // shows how the program ended and what it wrote to stderr, so a program
  // that died before writing anything can be told from output that was lost.
  internal static void AssertSameOutput(string expected, string output, int exitCode, string errors)
  {
    if (output == expected)
    {
      return;
    }

    var at = 0;
    while (at < expected.Length && at < output.Length && expected[at] == output[at])
    {
      at++;
    }

    Assert.Fail($"the output differs from the VM's at character {at} (exit code {exitCode}, 0x{exitCode:X8})\n"
                + $"--- expected ({expected.Length} characters) ---\n{expected}\n"
                + $"--- output ({output.Length} characters) ---\n{output}\n"
                + $"--- stderr ---\n{errors}");
  }

  // The exit status a process with this code shows: all 32 bits on Windows,
  // the lowest 8 elsewhere (so `exit(-2147483648)` exits with 0 on Linux).
  internal static int ExitStatus(int code) => OperatingSystem.IsWindows() ? code : code & 0xFF;

  // Two types of one name, the program's struct and a module's enum, each
  // get their own copy of a generic function and of a wrapper value: copies
  // are told apart by the type itself, not its name.
  [Fact]
  public void SameNamedTypes_GetCopiesOfTheirOwn()
  {
    File.WriteAllText(Path.Combine(_folder, "shapes.fors"), """
      enum Node { Leaf(n: int), Pair(left: Node, right: Node) }
      fn value(node: Node): int { node >> match { Leaf(n) { n } Pair(left, right) { value(left) + value(right) } } }
      pub fn demo(): int {
        0 -> mut total
        [Leaf(n: 1), Pair(left: Leaf(n: 2), right: Leaf(n: 3))] >> std.lists.enumerate >> for (_, node) {
          total + (node >> value) => total
        }
        total + ([1, 2] >> std.lists.map(Leaf) >> std.lists.first ?? Leaf(n: 0) >> value)
      }
      """);
    const string source = """
      use shapes
      struct Node { value: int }
      [Node(value: 4)] >> std.lists.enumerate >> print
      [Node(value: 5)] >> std.lists.first >> print
      shapes.demo() >> print
      """;
    var path = Path.Combine(_folder, "main.fors");
    File.WriteAllText(path, source);
    var emitted = Pipeline.EmitLlvm(source, path);
    Assert.Empty(emitted.Diagnostics);
    if (!ToolsAreThere(RuntimeFunctionsCalled(emitted.Text)))
    {
      return;
    }

    var ir = Path.Combine(_folder, "main.ll");
    var executable = NativeBuild.ExecutableName(Path.Combine(_folder, "main"));
    File.WriteAllText(ir, emitted.Text);
    Assert.True(NativeBuild.TryLink(ir, executable, out var error), error);
    var vmOutput = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run(source, vmOutput, path: path));
    var (exitCode, output, errors) = Execute(executable);

    AssertSameOutput(vmOutput.ToString(), output, exitCode, errors);
    Assert.Equal("", errors);
    Assert.Equal(0, exitCode);
  }

  // A module's private function used as a value in the module's own code
  // stays the module's when the main file has a function of the same name:
  // natively the name was looked up among the main file's functions first,
  // so `lists.map(grow)` in the module ran the main file's grow.
  [Fact]
  public void AModulesFunctionAsAValue_IsntTheMainFilesOfTheSameName()
  {
    File.WriteAllText(Path.Combine(_folder, "shapes.fors"), """
      use std.lists
      pub struct Box { size: int }
      pub fn doubled(boxes: [Box]): [Box] { boxes >> lists.map(grow) }
      pub fn grown(box: Box): Box { box >> grow }
      pub fn growing(): fn(Box): Box { grow }
      fn grow(b: Box): Box { Box(size: b.size * 2) }
      """);
    const string source = """
      use shapes
      use shapes.Box
      fn grow(b: Box): Box { Box(size: b.size + 100) }
      [Box(size: 1), Box(size: 3)] >> shapes.doubled >> print
      Box(size: 7) >> shapes.grown >> print
      shapes.growing() -> g
      Box(size: 5) >> g >> print
      Box(size: 5) >> grow >> print
      [Box(size: 1)] >> std.lists.map(grow) >> print
      """;
    var path = Path.Combine(_folder, "main.fors");
    File.WriteAllText(path, source);
    var emitted = Pipeline.EmitLlvm(source, path);
    Assert.Empty(emitted.Diagnostics);
    if (!ToolsAreThere(RuntimeFunctionsCalled(emitted.Text)))
    {
      return;
    }

    var ir = Path.Combine(_folder, "main.ll");
    var executable = NativeBuild.ExecutableName(Path.Combine(_folder, "main"));
    File.WriteAllText(ir, emitted.Text);
    Assert.True(NativeBuild.TryLink(ir, executable, out var error), error);
    var vmOutput = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run(source, vmOutput, path: path));
    Assert.Equal("""
      [Box(size: 2), Box(size: 6)]
      Box(size: 14)
      Box(size: 10)
      Box(size: 105)
      [Box(size: 101)]

      """, vmOutput.ToString());
    var (exitCode, output, errors) = Execute(executable);
    AssertSameOutput(vmOutput.ToString(), output, exitCode, errors);
  }

  // A program using a module of its own: its functions, generic ones too,
  // its structs and enums, through the module's name or by name.
  [Fact]
  public void AProgramWithAModule_PrintsWhatTheVmPrints()
  {
    File.WriteAllText(Path.Combine(_folder, "shapes.fors"), """
      pub struct Point { x: int, y: int }
      pub enum Shape { Circle(int), Square(int), Dot }
      pub fn area(s: Shape): int {
        s >> match {
          Circle(r) { 3 * r * r }
          Square(w) { scaled(w) }
          Dot { 0 }
        }
      }
      fn scaled(w: int): int { w * w }
      pub fn first[T](items: [T]): T? { items >> get(0) }
      pub fn shift(p: Point, by: int): Point { p with(x: p.x + by) }
      10 -> pub limit
      "x" -> secret
      pub fn double_limit(): string { "{limit * 2}{secret}" }
      """);
    const string source = """
      use shapes
      use shapes.{area, Shape, double_limit}
      [shapes.Circle(2), Square(3), shapes.Dot] -> all
      all >> for s { s >> area } >> print
      shapes.area(shapes.Square(4)) >> print
      shapes.first(["a", "b"]) >> print
      shapes.first(all) >> print
      shapes.Point(x: 1, y: 2) >> shapes.shift(10) >> print
      shapes.limit >> print
      double_limit() >> print
      """;
    var path = Path.Combine(_folder, "main.fors");
    File.WriteAllText(path, source);
    var emitted = Pipeline.EmitLlvm(source, path);
    Assert.Empty(emitted.Diagnostics);
    if (!ToolsAreThere(RuntimeFunctionsCalled(emitted.Text)))
    {
      return;
    }

    var ir = Path.Combine(_folder, "main.ll");
    var executable = NativeBuild.ExecutableName(Path.Combine(_folder, "main"));
    File.WriteAllText(ir, emitted.Text);
    Assert.True(NativeBuild.TryLink(ir, executable, out var error), error);
    var vmOutput = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run(source, vmOutput, path: path));
    var (exitCode, output, errors) = Execute(executable);

    AssertSameOutput(vmOutput.ToString(), output, exitCode, errors);
    Assert.Equal("", errors);
    Assert.Equal(0, exitCode);
  }

  // The examples the native backend compiles print their .out natively too.
  [Theory]
  [InlineData("fizzbuzz.fors")]
  [InlineData("fizzbuzz_while.fors")]
  [InlineData("calculator/main.fors")]
  public void AnExample_PrintsItsOutputNatively(string name)
  {
    var examples = ExamplesDirectory();
    var source = File.ReadAllText(Path.Combine(examples, name));
    var emitted = Pipeline.EmitLlvm(source, Path.Combine(examples, name));
    Assert.Empty(emitted.Diagnostics);
    if (!ToolsAreThere(RuntimeFunctionsCalled(emitted.Text)))
    {
      return;
    }

    var ir = Path.Combine(_folder, "example.ll");
    var executable = NativeBuild.ExecutableName(Path.Combine(_folder, "example"));
    File.WriteAllText(ir, emitted.Text);
    Assert.True(NativeBuild.TryLink(ir, executable, out var error), error);
    var (exitCode, output, errors) = Execute(executable);

    var expected = File.ReadAllText(Path.Combine(examples, Path.ChangeExtension(name, ".out"))).Replace("\r\n", "\n");
    Assert.Equal(expected, output);
    Assert.Equal("", errors);
    Assert.Equal(0, exitCode);
  }

  private static string ExamplesDirectory([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
    Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "examples"));

  // Where `fors build` writes: an executable (.exe on Windows) with the .ll
  // beside it, in a project's build/debug or build/release.

  private string InFolder(params string[] parts) => Path.Combine([_folder, .. parts]);

  private static int Invoke(params string[] args)
  {
    var result = new Fors.Cli.Commands.ForsCommand().Parse(args);
    Assert.Empty(result.Errors);
    return result.Invoke();
  }

  private void WriteProject()
  {
    File.WriteAllText(InFolder("fors.project"), "Project(name: \"demo\")");
    File.WriteAllText(InFolder("main.fors"), "6 * 7 >> print");
  }

  [Fact]
  public void InAProject_TheMainFile_IsBuiltAsTheProjectsName()
  {
    if (!ToolsAreThere())
    {
      return;
    }

    WriteProject();

    Assert.Equal(ExitCode.Success, Invoke("build", InFolder("main.fors")));
    var executable = NativeBuild.ExecutableName(InFolder("build", "debug", "demo"));
    Assert.True(File.Exists(InFolder("build", "debug", "demo.ll")));
    Assert.Equal((0, "42\n", ""), Execute(executable));
    Assert.False(File.Exists(InFolder("main.ll")));
    Assert.False(File.Exists(NativeBuild.ExecutableName(InFolder("main"))));
  }

  // The first process of a container (PID 1) gets no default action for a
  // signal it has no handler for, so without one `docker stop` would wait and
  // kill it. A program in a PID namespace of its own is that first process.
  [Fact]
  public void AsTheFirstProcess_AProgram_StopsOnSigterm()
  {
    if (!OperatingSystem.IsLinux() || !ToolsAreThere())
    {
      return;
    }

    File.WriteAllText(InFolder("main.fors"), """
      use std.time.durations
      "ready" >> print
      durations.seconds(60) >> durations.sleep
      """);
    Assert.Equal(ExitCode.Success, Invoke("build", InFolder("main.fors"), "-o", InFolder("main")));

    Process process;
    try
    {
      process = Process.Start(new ProcessStartInfo("unshare", ["-rp", "--fork", InFolder("main")])
      {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
      })!;
    }
    catch (System.ComponentModel.Win32Exception)
    {
      return;
    }

    using (process)
    {
      if (process.StandardOutput.ReadLine() != "ready")
      {
        // no user namespaces here, so unshare couldn't start it
        process.WaitForExit();
        return;
      }

      var children = File.ReadAllText($"/proc/{process.Id}/task/{process.Id}/children").Trim();
      Assert.Equal(0, Execute("kill", "-TERM", children).ExitCode);
      Assert.True(process.WaitForExit(TimeSpan.FromSeconds(10)), "the program didn't stop on SIGTERM");
      Assert.Equal(128 + 15, process.ExitCode);
    }
  }

  [Fact]
  public void InAProject_AnotherFile_IsBuiltAtItsPathInsideTheBuildFolder()
  {
    if (!ToolsAreThere())
    {
      return;
    }

    WriteProject();
    Directory.CreateDirectory(InFolder("tools"));
    File.WriteAllText(InFolder("tools", "gen.fors"), "1 >> print");

    Assert.Equal(ExitCode.Success, Invoke("build", InFolder("tools", "gen.fors")));
    Assert.True(File.Exists(InFolder("build", "debug", "tools", "gen.ll")));
    Assert.Equal((0, "1\n", ""), Execute(NativeBuild.ExecutableName(InFolder("build", "debug", "tools", "gen"))));
  }

  [Fact]
  public void InAProject_AFileNamedLikeTheProject_IsRefused()
  {
    WriteProject();
    File.WriteAllText(InFolder("demo.fors"), "1 >> print");

    Assert.Equal(ExitCode.Failure, Invoke("build", InFolder("demo.fors")));
    Assert.False(Directory.Exists(InFolder("build")));
  }

  [Fact]
  public void OutsideAProject_TheExecutable_IsNextToTheSource()
  {
    if (!ToolsAreThere())
    {
      return;
    }

    File.WriteAllText(InFolder("alone.fors"), "2 >> print");

    Assert.Equal(ExitCode.Success, Invoke("build", InFolder("alone.fors")));
    Assert.True(File.Exists(InFolder("alone.ll")));
    Assert.Equal((0, "2\n", ""), Execute(NativeBuild.ExecutableName(InFolder("alone"))));
    Assert.False(Directory.Exists(InFolder("build")));
  }

  // Like dotnet and cargo, only what changed is built again: an executable
  // whose program and runtime are as they were isn't linked again.
  [Fact]
  public void AnUnchangedProgram_IsntLinkedAgain_AndAChangedOneIs()
  {
    if (!ToolsAreThere())
    {
      return;
    }

    WriteProject();
    var executable = NativeBuild.ExecutableName(InFolder("build", "debug", "demo"));

    Assert.Equal(ExitCode.Success, Invoke("build", InFolder("main.fors")));
    var linked = File.GetLastWriteTimeUtc(executable);
    Assert.True(File.Exists(InFolder("build", "debug", "demo.stamp")));
    Thread.Sleep(20);
    Assert.Equal(ExitCode.Success, Invoke("build", InFolder("main.fors")));
    Assert.Equal(linked, File.GetLastWriteTimeUtc(executable));

    File.WriteAllText(InFolder("main.fors"), "6 * 8 >> print");
    Assert.Equal(ExitCode.Success, Invoke("build", InFolder("main.fors")));
    Assert.Equal((0, "48\n", ""), Execute(executable));
  }

  // Debug (the default, as dotnet build and cargo build) and release each
  // have a folder of their own, so switching keeps both builds.
  [Fact]
  public void DebugAndRelease_AreBuiltIntoFoldersOfTheirOwn()
  {
    if (!ToolsAreThere())
    {
      return;
    }

    WriteProject();

    Assert.Equal(ExitCode.Success, Invoke("build", InFolder("main.fors")));
    Assert.Equal(ExitCode.Success, Invoke("build", "-c", "release", InFolder("main.fors")));
    Assert.Equal(ExitCode.Success, Invoke("run", "-c", "release", InFolder("main.fors")));
    Assert.Equal((0, "42\n", ""), Execute(NativeBuild.ExecutableName(InFolder("build", "debug", "demo"))));
    Assert.Equal((0, "42\n", ""), Execute(NativeBuild.ExecutableName(InFolder("build", "release", "demo"))));
    Assert.NotEqual(File.ReadAllText(InFolder("build", "debug", "demo.stamp")),
      File.ReadAllText(InFolder("build", "release", "demo.stamp")));
  }

  [Theory]
  [InlineData("run")]
  [InlineData("test")]
  public void AConfiguration_WithTheVm_IsAUsageError(string command)
  {
    var result = new Fors.Cli.Commands.ForsCommand().Parse([command, "--vm", "-c", "release", "x.fors"]);

    Assert.Contains(result.Errors, e => e.Message == "--configuration is for native builds, not with --vm");
  }

  // A build is always an executable: there is no build for the VM.
  [Fact]
  public void Build_HasNoVm()
  {
    Assert.NotEmpty(new Fors.Cli.Commands.ForsCommand().Parse(["build", "--vm", "x.fors"]).Errors);
  }

  // `fors run` builds first, then runs the executable:
  // in a project where `build` puts it, and gives back its exit code.
  [Fact]
  public void RunningNatively_BuildsInTheProject_AndGivesTheExitCode()
  {
    if (!ToolsAreThere())
    {
      return;
    }

    WriteProject();
    File.WriteAllText(InFolder("main.fors"), "std.env.arguments() >> length >> exit");

    Assert.Equal(2, Invoke("run", InFolder("main.fors"), "a", "b"));
    Assert.True(File.Exists(NativeBuild.ExecutableName(InFolder("build", "debug", "demo"))));
    Assert.Equal(0, Invoke("run", InFolder("main.fors")));
  }

  // Outside a project, `run` builds into a cache folder, not next to the
  // source; a program with errors runs nothing.
  [Fact]
  public void RunningNatively_OutsideAProject_LeavesNothingNextToTheSource()
  {
    if (!ToolsAreThere())
    {
      return;
    }

    File.WriteAllText(InFolder("alone.fors"), "exit(5)");
    File.WriteAllText(InFolder("broken.fors"), "undefined_name >> print");

    Assert.Equal(5, Invoke("run", InFolder("alone.fors")));
    Assert.Equal(ExitCode.Failure, Invoke("run", InFolder("broken.fors")));
    Assert.Equal(["alone.fors", "broken.fors"], Directory.GetFileSystemEntries(_folder).Select(Path.GetFileName).Order());
  }

  // `fors test`: each test run natively gives what the
  // VM's does: passed or not, the failure's message and place, a failed
  // assert_eq's values, and the output in its order (dbg and eprint
  // included); the top-level code never runs, and module values do exist.
  [Fact]
  public void NativeTests_GiveWhatTheVmsGive()
  {
    if (!ToolsAreThere("fors_test_index", "fors_test_passed", "fors_test_assertion"))
    {
      return;
    }

    File.WriteAllText(InFolder("fors.project"), "Project(name: \"demo\")");
    File.WriteAllText(InFolder("common.fors"), "pub fn triple(n: int): int { n * 3 }\n4 -> pub base\n");
    const string source = """
      use common.{triple, base}
      fn double(n: int): int { n * 2 }
      5 -> limit
      "top level ran" >> print
      fn uses_limit(): int { limit }

      test "doubles" { double(4) >> assert_eq(8) }
      test "uses a module" { triple(base) >> assert_eq(12) }
      test "prints" {
        "hello" >> print
        7 >> dbg -> _
        "after" >> print
      }
      test "wrong list" { [1, 2, 3] >> assert_eq([1, 5, 3]) }
      test "wrong text" { "abc" >> assert_eq("abd") }
      test "divides by zero" {
        0 -> zero
        10 / zero >> print
      }
      test "exits" { exit(3) }
      test "returns early" {
        if double(1) == 2 { return }
        assert(false)
      }
      test "asserts" { assert(1 > 2) }
      test "prints then fails" {
        "one" >> print
        2 >> dbg -> _
        "three" >> std.io.console.eprint
        assert_eq(1, 2)
      }
      """;
    var path = InFolder("main.fors");
    File.WriteAllText(path, source);

    var vm = Pipeline.Test(source, path);
    var native = NativeTests.Run(source, path, _ => true, ErrorFormat.Short, out var fallback);
    Assert.Null(fallback);

    Assert.NotNull(native);
    Assert.Empty(native.Diagnostics);
    Assert.Equal(vm.Tests.Count, native.Tests.Count);
    foreach (var (expected, actual) in vm.Tests.Zip(native.Tests))
    {
      Assert.Equal(expected.Name, actual.Name);
      Assert.Equal(expected.Passed, actual.Passed);
      Assert.Equal(expected.Failure?.Message, actual.Failure?.Message);
      Assert.Equal(expected.Failure?.Span.Start.Line, actual.Failure?.Span.Start.Line);
      Assert.Equal(expected.Failure?.Span.Start.Column, actual.Failure?.Span.Start.Column);
      Assert.Equal(expected.Failure?.Span.End.Line, actual.Failure?.Span.End.Line);
      Assert.Equal(expected.Failure?.Span.End.Column, actual.Failure?.Span.End.Column);
      Assert.Equal(expected.Expected, actual.Expected);
      Assert.Equal(expected.Actual, actual.Actual);
      Assert.Equal(expected.Output, actual.Output);
    }

    Assert.Equal(6, native.Tests.Count(t => !t.Passed));
    Assert.True(File.Exists(NativeBuild.ExecutableName(InFolder("build", "debug", "demo.tests"))));
  }

  // Tests running tasks: natively, tasks take turns with the test as they
  // do on the VM, so even output whose order depends on the turns is the
  // VM's.
  [Fact]
  // A test build of a program running tasks freezes a module's globals
  // (std.log's default logger) when a task starts, and sharing a global's
  // type can declare a type nothing else used, here the block of Sink's
  // File case, which must still be among the type definitions.
  public void NativeTests_FreezeAModulesGlobalOfATypeNothingElseUses()
  {
    if (!ToolsAreThere("fors_test_index", "fors_task_spawn"))
    {
      return;
    }

    const string source = """
      use std.log
      use std.tasks
      test "a task runs" {
        tasks.scope(fn(scope) { scope >> tasks.spawn(fn() { none }) -> _ }) -> _
        assert(true)
      }
      """;
    var path = InFolder("frozen.fors");
    File.WriteAllText(path, source);

    var native = NativeTests.Run(source, path, _ => true, ErrorFormat.Short, out var fallback);
    Assert.Null(fallback);
    Assert.NotNull(native);
    Assert.True(Assert.Single(native.Tests).Passed);
  }

  [Fact]
  public void NativeTestsOfAClientAgainstServing_GiveWhatTheVmsGive()
  {
    if (!ToolsAreThere("fors_test_index", "fors_task_spawn"))
    {
      return;
    }

    var path = InFolder("client.fors");
    File.WriteAllText(path, HttpServingTests.ClientTests);

    var vm = Pipeline.Test(HttpServingTests.ClientTests, path);
    var native = NativeTests.Run(HttpServingTests.ClientTests, path, _ => true, ErrorFormat.Short, out var fallback);
    Assert.Null(fallback);

    Assert.NotNull(native);
    Assert.All(vm.Tests, test => Assert.True(test.Passed, test.Name));
    Assert.Equal(vm.Tests.Select(t => (t.Name, t.Passed)), native.Tests.Select(t => (t.Name, t.Passed)));
  }

  [Fact]
  public void NativeTestsWithTasks_GiveWhatTheVmsGive()
  {
    if (!ToolsAreThere("fors_test_index", "fors_task_spawn"))
    {
      return;
    }

    const string source = """
      use std.tasks
      test "turns" {
        tasks.channel() -> (to_a, from_a)
        tasks.channel() -> (to_b, from_b)
        tasks.scope(fn(s: tasks.Scope) {
          s >> tasks.spawn(fn() { from_a >> tasks.messages >> for n { "a {n}" >> print } }) -> _
          s >> tasks.spawn(fn() { from_b >> tasks.messages >> for n { "b {n}" >> print } }) -> _
          "main" >> print
          to_a >> tasks.send(1)
          to_b >> tasks.send(1)
          to_a >> tasks.send(2)
          to_b >> tasks.send(2)
          to_a >> tasks.close
          to_b >> tasks.close
        })
      }
      test "a task's assert" { [1, 2] >> tasks.map(fn(n: int) { n >> assert_eq(1) }) -> _ }
      test "map" { [1, 2, 3] >> tasks.map(fn(n: int): int { n * 2 }) >> assert_eq([2, 4, 6]) }
      """;
    var path = InFolder("tasks.fors");
    File.WriteAllText(path, source);

    var vm = Pipeline.Test(source, path);
    var native = NativeTests.Run(source, path, _ => true, ErrorFormat.Short, out var fallback);
    Assert.Null(fallback);

    Assert.NotNull(native);
    Assert.Equal(vm.Tests.Count, native.Tests.Count);
    foreach (var (expected, actual) in vm.Tests.Zip(native.Tests))
    {
      Assert.Equal(expected.Passed, actual.Passed);
      Assert.Equal(expected.Failure?.Message, actual.Failure?.Message);
      Assert.Equal(expected.Failure?.Span.Start.Line, actual.Failure?.Span.Start.Line);
      Assert.Equal(expected.Expected, actual.Expected);
      Assert.Equal(expected.Actual, actual.Actual);
      Assert.Equal(expected.Output, actual.Output);
    }

    Assert.Equal("main\na 1\na 2\nb 1\nb 2\n", native.Tests[0].Output);
    Assert.Equal(("2", "1"), (native.Tests[1].Actual, native.Tests[1].Expected));
  }

  // A program the native backend refuses (values whose types it is told
  // are unknown, on purpose) fails, saying what it refuses and where, with
  // no note about installing anything, traced too; on the VM it runs, and
  // traces.
  [Fact]
  public void WhatTheNativeBackendRefuses_Fails_ButRunsOnTheVm()
  {
    if (!ToolsAreThere())
    {
      return;
    }

    File.WriteAllText(InFolder("mixed.fors"), "fn(a: unknown, b: unknown) { [a, b] }(1, \"a\") >> print\n");
    var cli = typeof(Fors.Cli.Commands.ForsCommand).Assembly.Location;

    var (exitCode, output, errors) = Execute("dotnet", cli, "run", InFolder("mixed.fors"));
    var tracedNatively = Execute("dotnet", cli, "run", "--trace", InFolder("mixed.fors"));
    var traced = Execute("dotnet", cli, "run", "--vm", "--trace", InFolder("mixed.fors"));

    Assert.Equal(1, exitCode);
    Assert.Equal("", output);
    Assert.Matches(@"^error: can't build natively: the native backend doesn't support .+ yet \(.*mixed\.fors:1:\d+\)\r?\n$",
      errors);
    Assert.Equal((exitCode, output, errors), tracedNatively);
    Assert.Equal((0, "[1, \"a\"]\n"), (traced.ExitCode, traced.Output));
    Assert.DoesNotContain("note:", traced.Errors);
    Assert.Contains(">> print", traced.Errors);
  }

  // A runtime error in a module's code names the module's file, as on the
  // VM, also when the module is reached through the standard library.
  [Theory]
  [InlineData("0 >> utils.half >> print")]
  [InlineData("[1, 0] >> std.lists.map(utils.half) >> print")]
  public void ARuntimeErrorInAModule_NamesTheModulesFile(string call)
  {
    if (!ToolsAreThere("fors_fail", "fors_set_files"))
    {
      return;
    }

    File.WriteAllText(InFolder("fors.project"), "Project(name: \"demo\")");
    File.WriteAllText(InFolder("utils.fors"), "pub fn half(n: int): int {\n  100 / n\n}\n");
    File.WriteAllText(InFolder("main.fors"), $"use utils\n\"before\" >> print\n{call}\n");
    var cli = typeof(Fors.Cli.Commands.ForsCommand).Assembly.Location;

    foreach (var format in new[] { "short", "frame" })
    {
      var vm = Execute("dotnet", cli, "run", "--vm", "--error-format", format, InFolder("main.fors"));
      var native = Execute("dotnet", cli, "run", "--error-format", format, InFolder("main.fors"));

      Assert.Contains("utils.fors:2:3", vm.Errors);
      Assert.Equal((vm.ExitCode, vm.Output), (native.ExitCode, native.Output));
      Assert.Equal(vm, native);
    }
  }

  // Without clang, run, test and build fail, saying why and where to learn
  // how to install it; the VM runs a program only when asked.
  [Fact]
  public void WithoutClang_RunTestAndBuildFail_SayingHowToInstallIt()
  {
    var dotnet = Environment.ProcessPath is { } process && Path.GetFileNameWithoutExtension(process) == "dotnet"
      ? process
      : Path.Combine(RuntimeEnvironment(), OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
    var folder = Path.GetDirectoryName(dotnet)!;
    if (!File.Exists(dotnet) || File.Exists(Path.Combine(folder, OperatingSystem.IsWindows() ? "clang.exe" : "clang")))
    {
      return;
    }

    // on Windows, clang is found in LLVM's usual folder without the PATH
    // too, so it can't be hidden where it is installed there
    if (OperatingSystem.IsWindows() && File.Exists(Path.Combine(
          Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LLVM", "bin", "clang.exe")))
    {
      return;
    }

    File.WriteAllText(InFolder("plain.fors"), "fn double(n: int): int { n * 2 }\n21 >> double >> print\n"
                                              + "test \"doubles\" { 2 >> double >> assert_eq(4) }\n");
    var cli = typeof(Fors.Cli.Commands.ForsCommand).Assembly.Location;

    var run = ExecuteWithPath(folder, dotnet, cli, "run", InFolder("plain.fors"));
    var test = ExecuteWithPath(folder, dotnet, cli, "test", InFolder("plain.fors"));
    var build = ExecuteWithPath(folder, dotnet, cli, "build", InFolder("plain.fors"));
    var vm = ExecuteWithPath(folder, dotnet, cli, "run", "--vm", InFolder("plain.fors"));

    const string howTo = "note: `fors setup` says how to install what native builds need";
    Assert.Equal((ExitCode.Failure, "", $"error: can't build natively: clang isn't installed\n{howTo}\n"),
      (run.ExitCode, run.Output, run.Errors.Replace("\r\n", "\n")));
    Assert.Equal(ExitCode.Failure, test.ExitCode);
    Assert.Contains("can't build its tests natively: clang isn't installed", test.Errors);
    Assert.Contains(howTo, test.Errors);
    Assert.Equal(ExitCode.Failure, build.ExitCode);
    Assert.Contains("can't build natively: clang isn't installed", build.Errors);
    Assert.Contains(howTo, build.Errors);
    Assert.Equal((0, "42\n"), (vm.ExitCode, vm.Output));
  }

  // The folder of the .NET installation running the tests.
  private static string RuntimeEnvironment() =>
    Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..",
      ".."));

  // A runtime error of a native run is shown in a frame around its source,
  // as the VM's are, with a failed assert_eq's two values.
  [Fact]
  public void ARuntimeErrorOfANativeRun_IsShownAsTheVmShowsIt()
  {
    if (!ToolsAreThere("fors_fail"))
    {
      return;
    }

    File.WriteAllText(InFolder("fails.fors"), "\"before\" >> print\nassert_eq([1, 2], [1, 3])\n");
    var cli = typeof(Fors.Cli.Commands.ForsCommand).Assembly.Location;

    var vm = Execute("dotnet", cli, "run", "--vm", InFolder("fails.fors"));
    var native = Execute("dotnet", cli, "run", InFolder("fails.fors"));

    Assert.Contains("actual:   [1, 2]", vm.Errors);
    Assert.Contains("^^^^^^^^^^^^^^^^^^^^^^^^^", vm.Errors);
    Assert.Equal(vm, native);
  }

  [Fact]
  public void WithAnOutput_TheExecutable_IsWhereItSays()
  {
    if (!ToolsAreThere())
    {
      return;
    }

    WriteProject();

    Assert.Equal(ExitCode.Success,
      Invoke("build", InFolder("main.fors"), "-o", InFolder("answer")));
    Assert.True(File.Exists(InFolder("answer.ll")));
    Assert.Equal((0, "42\n", ""), Execute(NativeBuild.ExecutableName(InFolder("answer"))));
    Assert.False(Directory.Exists(InFolder("build")));
  }

  // The runtime counts the texts it makes and frees, and with
  // FORS_CHECK_LEAKS set, ends a program that leaves any alive with an
  // error (the programs above all run with it set, so each frees all).
  [Fact]
  public void TheLeakCheck_FindsATextNeverFreed()
  {
    if (!ToolsAreThere("fors_text_from_int", "fors_check_leaks"))
    {
      return;
    }

    var ir = Path.Combine(_folder, "leak.ll");
    File.WriteAllText(ir, """
      declare ptr @fors_text_from_int(i64)
      declare void @fors_check_leaks()
      define i32 @main() {
        %t = call ptr @fors_text_from_int(i64 1)
        call void @fors_check_leaks()
        ret i32 0
      }
      """);
    var executable = NativeBuild.ExecutableName(Path.Combine(_folder, "leak"));
    Assert.True(NativeBuild.TryLink(ir, executable, out var error), error);

    Assert.Equal((1, "", "fors: 1 object was never freed\n"), Execute(executable));
  }

  // The runtime's functions the IR calls.
  private static string[] RuntimeFunctionsCalled(string ir) =>
  [
    .. System.Text.RegularExpressions.Regex.Matches(ir, @"call [^@]*@(fors_\w+)\(")
      .Select(m => m.Groups[1].Value)
      .Distinct(),
  ];

  // clang, cargo and a runtime that defines what the compiled code calls
  // (by default what every program calls; text needs more).
  internal static bool ToolsAreThere(params string[] needed)
  {
    if (needed.Length == 0)
    {
      needed = ["fors_set_file", "fors_print_int", "fors_print_bool", "fors_fail"];
    }

    if (!NativeBuild.IsSupported || NativeBuild.FindRuntime() is not { } runtime)
    {
      return false;
    }

    try
    {
      if (Execute("clang", "--version").ExitCode != 0
          || Execute("cargo", "build", "--release", "--quiet", "--manifest-path",
            Path.Combine(runtime, "Cargo.toml")).ExitCode != 0)
      {
        return false;
      }
    }
    catch (System.ComponentModel.Win32Exception)
    {
      return false;
    }

    var library = File.ReadAllText(NativeBuild.RuntimeLibrary(runtime));
    return needed.All(library.Contains);
  }

  private static (int ExitCode, string Output, string Errors) Execute(string program, params string[] arguments) =>
    ExecuteWithPath(null, program, arguments);

  // With path, the PATH the program is started with.
  private static (int ExitCode, string Output, string Errors) ExecuteWithPath(string? path, string program,
    params string[] arguments)
  {
    // The runtime writes UTF-8; Windows would read it in the console's code
    // page otherwise.
    var start = new ProcessStartInfo(program)
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardOutputEncoding = System.Text.Encoding.UTF8,
      StandardErrorEncoding = System.Text.Encoding.UTF8,
      Environment = { ["FORS_CHECK_LEAKS"] = "1" },
    };
    if (path is not null)
    {
      start.Environment["PATH"] = path;
    }

    foreach (var argument in arguments)
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    var output = process.StandardOutput.ReadToEndAsync();
    var errors = process.StandardError.ReadToEnd();
    process.WaitForExit();
    return (process.ExitCode, output.Result, errors);
  }
}
