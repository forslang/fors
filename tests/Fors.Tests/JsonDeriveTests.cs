namespace Fors.Tests;

// `struct User: json.Jsonable` and `enum Shape: json.Jsonable`: the derive
// is written out as an impl in Fors before checking, and json.encode,
// json.decode and their list forms work on the type.
public class JsonDeriveTests
{
  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output);
    Assert.True(diagnostics.Count == 0, string.Join("\n", diagnostics.Select(d => d.Message)));
    return output.ToString();
  }

  private static IReadOnlyList<Diagnostic> Errors(string source) => Pipeline.Run(source, new StringWriter());

  [Fact]
  public void AStruct_IsAnObjectOfItsFields()
  {
    const string source = """
      use std.json
      struct User: json.Jsonable { id: int, name: string, ok: bool, score: float }
      User(id: 1, name: "Ada", ok: true, score: 2.5) >> json.encode >> print
      """;

    Assert.Equal("{\"id\":1,\"name\":\"Ada\",\"ok\":true,\"score\":2.5}\n", Run(source));
  }

  [Fact]
  public void Decoding_GivesTheValueBack()
  {
    const string source = """
      use std.json
      struct P: json.Jsonable { x: int, ys: [int], m: [string: [string]], o: int?, t: (int, string) }
      P(x: 1, ys: [2, 3], m: ["a": ["b"]], o: none, t: (4, "c")) -> p
      p >> json.encode -> text
      text >> print
      text >> json.decode -> back: Result[P, json.JsonError]
      (back == Ok(p)) >> print
      """;

    Assert.Equal("{\"m\":{\"a\":[\"b\"]},\"o\":null,\"t\":[4,\"c\"],\"x\":1,\"ys\":[2,3]}\ntrue\n", Run(source));
  }

  [Fact]
  public void MissingFields_TakeTheirDefault_OrNoneWhenOptional()
  {
    const string source = """
      use std.json
      struct P: json.Jsonable { x: int, tags: [string] = ["t"], n: int = 7, o: string? }
      "\{\"x\": 1}" >> json.decode -> p: Result[P, json.JsonError]
      p >> print
      """;

    Assert.Equal("Ok(P(x: 1, tags: [\"t\"], n: 7, o: none))\n", Run(source));
  }

  // The derive's code lives in std.json, where the struct's own cases and
  // structs aren't names: a default made of them is written with the
  // names the derive gives the struct's types there.
  [Fact]
  public void ADefaultOfCasesAndStructs_IsTheDefaultWhenMissing()
  {
    const string source = """
      use std.json
      enum Page: json.Jsonable { Home, Single(id: int), Pair(int, string) }
      struct Inner: json.Jsonable { at: Page = Home, n: int = 2 }
      struct P: json.Jsonable {
        page: Page = Home,
        single: Page = Single(id: 3),
        pair: Page? = (Pair(1, "a")),
        inner: Inner = Inner(at: Single(id: 4)),
        plain: Inner = Inner(),
        pages: [Page] = [Home, Single(id: 5)],
        keyed: [string: Page] = ["a": Home],
        tuple: (Page, int) = (Home, 6),
      }
      r"{}" >> json.decode -> read: Result[P, json.JsonError]
      read >> print
      (read == Ok(P())) >> print
      """;

    Assert.Equal("Ok(P(page: Home, single: Single(id: 3), pair: Pair(1, \"a\"), inner: Inner(at: Single(id: 4), n: 2), "
                 + "plain: Inner(at: Home, n: 2), pages: [Home, Single(id: 5)], keyed: [\"a\": Home], tuple: (Home, 6)))\ntrue\n", Run(source));
  }

  [Fact]
  public void UnknownFields_AreIgnored()
  {
    const string source = """
      use std.json
      struct P: json.Jsonable { x: int }
      "\{\"x\": 1, \"y\": 2}" >> json.decode -> p: Result[P, json.JsonError]
      p >> print
      """;

    Assert.Equal("Ok(P(x: 1))\n", Run(source));
  }

  [Theory]
  [InlineData("{\"x\": \"1\"}", "x: expected an int, found text")]
  [InlineData("{}", "x is missing")]
  [InlineData("[1]", "expected an object, found an array")]
  [InlineData("{\"x\": 1, \"inner\": {\"ys\": [1, \"a\"]}}", "inner.ys[1]: expected an int, found text")]
  [InlineData("{\"x\": 1, \"inner\": {\"ys\": []}, \"t\": [1]}", "t: expected an array of 2 items, found an array")]
  [InlineData("{\"x\": 1,", "expected a key in double quotes")]
  public void AnError_SaysWhereItIs(string json, string message)
  {
    var source = $$"""
      use std.json
      struct Inner: json.Jsonable { ys: [int] }
      struct P: json.Jsonable { x: int, inner: Inner?, t: (int, int)? }
      "{{json.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("{", "\\{")}}" >> json.decode -> p: Result[P, json.JsonError]
      p >> match { Ok(_) { "ok" } Err(e) { e.message } } >> print
      """;

    Assert.StartsWith(message, Run(source));
  }

  [Fact]
  public void AnEnumWithoutValues_IsItsCasesName()
  {
    const string source = """
      use std.json
      enum Color: json.Jsonable { Red, Green }
      Green >> json.encode >> print
      "\"Red\"" >> json.decode -> red: Result[Color, json.JsonError]
      red >> print
      "\"Blue\"" >> json.decode -> blue: Result[Color, json.JsonError]
      blue >> print
      """;

    Assert.Equal("\"Green\"\nOk(Red)\nErr(JsonError(message: \"\\\"Blue\\\" isn't a Color\", line: none, column: none))\n",
      Run(source));
  }

  [Fact]
  public void AnEnumWithValues_IsAnObjectWithItsType()
  {
    const string source = """
      use std.json
      enum Shape: json.Jsonable { Circle(radius: float), Pair(int, string), Empty }
      [Circle(radius: 1.5), Pair(2, "b"), Empty] >> json.encode -> text
      text >> print
      text >> json.decode -> back: Result[[Shape], json.JsonError]
      back >> print
      """;

    Assert.Equal("[{\"radius\":1.5,\"type\":\"Circle\"},{\"type\":\"Pair\",\"values\":[2,\"b\"]},{\"type\":\"Empty\"}]\n"
                 + "Ok([Circle(radius: 1.5), Pair(2, \"b\"), Empty])\n", Run(source));
  }

  // A recursive enum refers to its own impl.
  [Fact]
  public void ARecursiveType_Works()
  {
    const string source = """
      use std.json
      enum Expr: json.Jsonable { Num(int), Add(left: Expr, right: Expr) }
      Add(left: Num(1), right: Add(left: Num(2), right: Num(3))) -> e
      e >> json.encode >> print
      e >> json.encode >> json.decode -> back: Result[Expr, json.JsonError]
      (back == Ok(e)) >> print
      """;

    Assert.Equal("{\"left\":{\"type\":\"Num\",\"values\":[1]},\"right\":{\"left\":{\"type\":\"Num\",\"values\":[2]},"
                 + "\"right\":{\"type\":\"Num\",\"values\":[3]},\"type\":\"Add\"},\"type\":\"Add\"}\ntrue\n", Run(source));
  }

  // The trait may be named any way the file reaches it.
  [Theory]
  [InlineData("use std.json", "json.Jsonable", "json")]
  [InlineData("use std.json -> j", "j.Jsonable", "j")]
  [InlineData("use std.json.Jsonable\nuse std.json", "Jsonable", "json")]
  [InlineData("use std.json.{Jsonable -> J}\nuse std.json", "J", "json")]
  [InlineData("", "std.json.Jsonable", "std.json")]
  public void TheTrait_MayBeNamedAnyWay(string use, string trait, string module)
  {
    var source = $$"""
      {{use}}
      struct P: {{trait}} { x: int }
      P(x: 1) >> {{module}}.encode >> print
      """;

    Assert.Equal("{\"x\":1}\n", Run(source));
  }

  // Another derive next to it stays.
  [Fact]
  public void OtherDerives_Stay()
  {
    const string source = """
      use std.json
      struct P: Ordered + json.Jsonable { x: int }
      [P(x: 2), P(x: 1)] >> std.lists.sort >> json.encode >> print
      """;

    Assert.Equal("[{\"x\":1},{\"x\":2}]\n", Run(source));
  }

  // A type that isn't Jsonable (a struct written by hand counts) is said
  // once, at the field's type.
  [Fact]
  public void AFieldOfAStructThatIsntJsonable_IsReportedAtItsType()
  {
    const string source = """
      use std.json
      struct Point { x: int }
      struct P: json.Jsonable { p: [Point] }
      """;

    var error = Assert.Single(Errors(source));
    Assert.Equal("Point isn't Jsonable", error.Message);
    Assert.Equal((3, 31), (error.Span.Start.Line, error.Span.Start.Column));
  }

  [Fact]
  public void AnImplWrittenByHand_Counts()
  {
    const string source = """
      use std.json
      struct Point { x: int }
      impl json.Jsonable for Point {
        fn to_json(p: Point): json.Json { json.Int(p.x) }
        fn from_json(j: json.Json, path: string): Result[Point, json.JsonError] {
          j >> json.from_json(path) -> x: Result[int, json.JsonError]
          x ?>> then n { Point(x: n) }
        }
      }
      struct P: json.Jsonable { p: Point }
      P(p: Point(x: 3)) >> json.encode >> print
      """;

    Assert.Equal("{\"p\":3}\n", Run(source));
  }

  [Theory]
  [InlineData("fn(int): int", "fn(int): int can't be turned into JSON")]
  [InlineData("range", "range can't be turned into JSON")]
  [InlineData("[int: string]", "a Jsonable map's keys must be text, since JSON's object keys are")]
  public void ATypeThatCantBeJson_IsReported(string type, string message)
  {
    var error = Assert.Single(Errors($"use std.json\nstruct P: json.Jsonable {{ f: {type} }}\n"));
    Assert.Equal(message, error.Message);
  }

  // The `use` the derive names counts as used.
  [Fact]
  public void TheUse_IsntUnused()
  {
    var compiled = Pipeline.Compile("use std.json\nstruct P: json.Jsonable { x: int }\nP(x: 1) >> print\n");
    Assert.Empty(compiled.Diagnostics);
    Assert.Empty(compiled.Warnings);
  }

  // A generic function's type parameter that nothing among its arguments
  // tells is told by the type wanted where the call stands.
  [Fact]
  public void AGenericCall_TakesItsTypeFromWhereItStands()
  {
    const string source = """
      fn empty[T](): [T] { [] }
      empty() -> xs: [string]
      xs >> push("a") >> print
      """;

    Assert.Equal("[\"a\"]\n", Run(source));
  }

  // The derived impl isn't in the outline and nothing of it is highlighted
  // or hovered.
  [Fact]
  public void TheEditor_DoesntSeeTheDerivedImpl()
  {
    const string source = "use std.json\nstruct P: json.Jsonable { x: int, ys: [int] }\n";
    var analysis = Pipeline.Analyze(source);

    Assert.DoesNotContain(analysis.Outline, i => i.Name.StartsWith("impl"));
    Assert.All(analysis.Highlights, h => Assert.True(h.Span.End.Index > h.Span.Start.Index, h.ToString()));
    Assert.All(analysis.Symbols, s => Assert.True(s.Span.End.Index > s.Span.Start.Index, s.Name));
  }

  [Fact]
  public void Query_EncodesKeysAndValues()
  {
    const string source = """
      use std.http
      ["q": "a b", "page": "2", "x": "é&=/"] >> http.query >> print
      "a-b_c.d~e f" >> http.url_encode >> print
      [:] >> http.query >> print
      """;

    Assert.Equal("page=2&q=a%20b&x=%C3%A9%26%3D%2F\na-b_c.d~e%20f\n\n", Run(source));
  }

  // The time types are Jsonable: the four with a calendar or a clock as
  // their ISO 8601 text, a duration as its nanoseconds.
  [Fact]
  public void TheTimeTypes_AreJsonable()
  {
    const string source = """
      use std.json
      use std.time.{dates, durations, times, timestamps}
      use std.time.date_times.DateTime
      use std.time.dates.Date
      use std.time.durations.Duration
      use std.time.times.Time
      use std.time.timestamps.Timestamp
      struct Event: json.Jsonable { at: Timestamp, day: Date, opens: Time, local: DateTime, takes: Duration }
      "2026-11-12T14:30:00Z" >> timestamps.parse ?? timestamps.now() -> at
      Event(at: at, day: (at >> timestamps.to_utc).date, opens: "09:30" >> times.parse ?? times.midnight,
        local: at >> timestamps.to_utc, takes: durations.seconds(90)) -> event
      event >> json.encode -> text
      text >> print
      text >> json.decode -> back: Result[Event, json.JsonError]
      (back == Ok(event)) >> print
      "\"yesterday\"" >> json.decode -> bad: Result[Timestamp, json.JsonError]
      bad >> print
      "[\"2026-02-30\"]" >> json.decode -> days: Result[[Date], json.JsonError]
      days >> print
      """;

    Assert.Equal(
      "{\"at\":\"2026-11-12T14:30:00Z\",\"day\":\"2026-11-12\",\"local\":\"2026-11-12T14:30:00\","
      + "\"opens\":\"09:30:00\",\"takes\":90000000000}\n"
      + "true\n"
      + "Err(JsonError(message: \"\\\"yesterday\\\" has no time zone: end it with Z for UTC, or an offset such as "
      + "+01:00\", line: none, column: none))\n"
      + "Err(JsonError(message: \"[0]: 2026-02-30 is not a date\", line: none, column: none))\n",
      Run(source));
  }

  // A type from another module that isn't Jsonable can't be given an impl
  // here (only its module or std.json's may), so the hint says to convert.
  [Fact]
  public void AnotherModulesTypeThatIsntJsonable_SaysToConvert()
  {
    const string source = """
      use std.json
      use std.http.HttpError
      struct Failure: json.Jsonable { error: HttpError }
      """;

    // once for to_json and once for from_json
    var errors = Errors(source).Where(d => d.Message == "HttpError doesn't implement Jsonable").ToList();
    Assert.NotEmpty(errors);
    Assert.All(errors, e => Assert.StartsWith("only the module declaring Jsonable or HttpError can implement it", e.Hint));
  }

  // A type of the file itself still gets the hint to write the impl.
  [Fact]
  public void AFilesOwnTypeThatIsntJsonable_SaysToWriteTheImpl()
  {
    const string source = """
      use std.json
      struct Inner { x: int }
      fn f(i: Inner): json.Json { i >> json.to_json }
      """;

    var error = Assert.Single(Errors(source), d => d.Message == "Inner doesn't implement Jsonable");
    Assert.Equal("write impl Jsonable for Inner { … }", error.Hint);
  }

  // decode's type can be told further along the flow, after a match or a
  // fallback, by the bind at its end.
  [Theory]
  [InlineData("text >> json.decode >> match { Ok(a) { a } Err(_) { exit(1) } } -> article: Article")]
  [InlineData("text >> json.decode(_) ?? exit(1) -> article: Article")]
  [InlineData("text >> json.decode -> got\ngot >> match { Ok(a) { a } Err(_) { exit(1) } } -> article: Article")]
  public void DecodesType_MayBeToldLaterInTheFlow(string flow)
  {
    var source = $$"""
      use std.json
      struct Article: json.Jsonable { title: string }
      "\{\"title\": \"x\"}" -> text
      {{flow}}
      article >> print
      """;

    Assert.Equal("Article(title: \"x\")\n", Run(source));
  }

  [Fact]
  public void DecodesType_ToldNowhere_IsAnError()
  {
    const string source = """
      use std.json
      "1" >> json.decode -> got
      got >> print
      """;

    Assert.Contains(Errors(source), d => d.Message == "can't tell which Jsonable 'decode' should use: the type of its T isn't known");
  }

  private const string Keys = """
    use std.json
    enum Status: json.Jsonable { @json.Key(name: "active") Active, Banned }
    struct User: json.Jsonable {
      @json.Key(name: "userName") user_name: string
      @json.Key(omit_default: true) message: string? = none
      @json.Key(omit_default: true) tries: int = 0
      @json.Key(skip: true) password_hash: string = ""
      status: Status
    }

    """;

  [Fact]
  public void AKeyAttribute_RenamesOmitsAndSkips()
  {
    Assert.Equal("""
      {"status":"active","userName":"ada"}
      {"message":"hi","status":"Banned","tries":3,"userName":"bob"}
      Ok(User(user_name: "cy", message: none, tries: 2, password_hash: "", status: Active))
      Ok(User(user_name: "bob", message: "hi", tries: 3, password_hash: "", status: Banned))

      """, Run(Keys + """
      User(user_name: "ada", password_hash: "secret", status: Active) >> json.encode >> print
      User(user_name: "bob", message: "hi", tries: 3, status: Banned, password_hash: "x") -> full
      full >> json.encode >> print
      "\{\"userName\": \"cy\", \"tries\": 2, \"password_hash\": \"hacked\", \"status\": \"active\"}" >> json.decode -> back: Result[User, json.JsonError]
      back >> print
      full >> json.encode >> json.decode -> again: Result[User, json.JsonError]
      again >> print
      """));
  }

  [Fact]
  public void TheRenamedKey_IsTheOneRead()
  {
    var output = Run(Keys + """
      "\{\"user_name\": \"x\", \"status\": \"Active\"}" >> json.decode -> wrong: Result[User, json.JsonError]
      wrong >> print
      """);

    Assert.Contains("userName is missing", output);
  }

  [Theory]
  [InlineData("struct P: json.Jsonable { @json.Key(skip: true) x: int }",
    "'x' is skipped, so it needs a default to have a value when read back")]
  [InlineData("struct P: json.Jsonable { @json.Key(omit_default: true) x: int }",
    "'x' is left out when it equals its default, so it needs one")]
  [InlineData("struct P: json.Jsonable { @json.Key(name: \"b\") a: int, b: int }",
    "'a' and 'b' both use the JSON key \"b\"")]
  [InlineData("enum E: json.Jsonable { @json.Key(name: \"B\") A, B }", "two cases of E are both \"B\" in JSON")]
  [InlineData("enum E: json.Jsonable { @json.Key(skip: true) A, B }", "a case can only be given another name: @json.Key(name: \"…\")")]
  [InlineData("struct P: json.Jsonable { @json.Key(nme: \"b\") a: int }", "Key has no field 'nme'")]
  [InlineData("@json.Names(fields: json.Camel) struct P: json.Jsonable { a_b: int, aB: int }",
    "'a_b' and 'aB' both use the JSON key \"aB\"")]
  [InlineData("@json.Names(cases: json.Snake) enum E: json.Jsonable { NotFound, @json.Key(name: \"not_found\") C }",
    "two cases of E are both \"not_found\" in JSON")]
  [InlineData("@json.Names(fields: \"camel\") struct P: json.Jsonable { a: int }", "expected Style?, found string")]
  public void AWrongKeyAttribute_IsReported(string declaration, string message)
  {
    Assert.Contains(Errors("use std.json\n" + declaration), d => d.Message == message);
  }

  // `@json.Names(…)` before a struct or enum styles all its names at once,
  // a field's or case's own `@json.Key(name: …)` still winning.
  [Fact]
  public void NamesStyleAWholeType_BothWays()
  {
    const string source = """
      use std.json

      @json.Names(cases: json.Snake)
      enum Code: json.Jsonable { InvalidRequest, NotFound, @json.Key(name: "gone!") Gone, HTTPError }

      @json.Names(fields: json.Camel)
      struct ApiError: json.Jsonable {
        code: Code
        error_message: string
        @json.Key(name: "x") retry_after: int? = none
      }

      @json.Names(cases: json.Kebab, fields: json.Upper)
      enum Shape: json.Jsonable { Circle(radius_px: int), BigRect(width_px: int, height_px: int) }

      ApiError(code: InvalidRequest, error_message: "bad") >> json.encode -> text
      text >> print
      text >> json.decode -> back: Result[ApiError, json.JsonError]
      back >> print
      "[\"not_found\", \"gone!\", \"http_error\"]" >> json.decode -> codes: Result[[Code], json.JsonError]
      codes >> print
      [Circle(radius_px: 2), BigRect(width_px: 3, height_px: 4)] >> json.encode -> shapes
      shapes >> print
      shapes >> json.decode -> shapes_back: Result[[Shape], json.JsonError]
      shapes_back >> print
      """;

    Assert.Equal("""
      {"code":"invalid_request","errorMessage":"bad","x":null}
      Ok(ApiError(code: InvalidRequest, error_message: "bad", retry_after: none))
      Ok([NotFound, Gone, HTTPError])
      [{"RADIUS_PX":2,"type":"circle"},{"HEIGHT_PX":4,"WIDTH_PX":3,"type":"big-rect"}]
      Ok([Circle(radius_px: 2), BigRect(width_px: 3, height_px: 4)])

      """, Run(source));
  }

  [Theory]
  [InlineData("created_at", "Camel", "createdAt")]
  [InlineData("created_at", "Pascal", "CreatedAt")]
  [InlineData("InvalidRequest", "Snake", "invalid_request")]
  [InlineData("InvalidRequest", "Kebab", "invalid-request")]
  [InlineData("createdAt", "Upper", "CREATED_AT")]
  [InlineData("HTTPError", "Snake", "http_error")]
  [InlineData("user-id2", "Camel", "userId2")]
  [InlineData("x2Y", "Snake", "x2_y")]
  public void Styled_SplitsAndJoinsWords_AsTheCheckDoes(string name, string style, string expected)
  {
    Assert.Equal($"\"{expected}\"\n", Run($"use std.json\n\"{name}\" >> json.styled(json.{style}) >> std.json.encode >> print"));
    Assert.Equal(expected, JsonStyles.Styled(name, style));
  }
}
