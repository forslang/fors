namespace Fors.Tests;

// std.http's tools for handlers: bodies as JSON or a form, headers, typed
// path and query parameters (each a 400 response as its Err), cookies read
// and set, and middleware (logged, cors).
public class HttpServerToolsTests
{
  private const string Uses = "use std.http\nuse std.http.{Request, Response, Cookie}\nuse std.json\n";

  // A request's answer as sent, as text.
  private const string App = """
    fn sent(response: Response): string { response >> http.written >> std.binary.to_text ?? "" }
    fn shown_error(r: Response): string {
      r.body >> std.binary.to_text ?? "" -> body
      "{r.status} {body}"
    }
    fn header_of(r: Response, name: string): string { r.headers >> get(name) ?? "none" }

    """;

  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(Uses + App + source, output);
    Assert.Empty(errors);
    return output.ToString().Replace("\r\n", "\n");
  }

  [Fact]
  public void ABody_IsReadAsTheJsonTypeWanted_OrIsA400()
  {
    Assert.Equal("""
      Ok(User(name: "Ada", age: 36))
      400 the body isn't what was wanted: age is missing
      400 the body isn't JSON: expected a key in double quotes, found 'n' (line 1, column 2)
      400 the body isn't UTF-8 text

      """, Run("""
      struct User: json.Jsonable { name: string, age: int }
      fn read(body: bytes): string {
        http.request(http.Post, "/") with(body: body) >> http.body_json -> user: Result[User, Response]
        user >> match {
          Ok(u) { "{Ok(u)}" }
          Err(r) { r >> shown_error }
        }
      }
      "\{\"name\": \"Ada\", \"age\": 36}" >> bytes >> read >> print
      "\{\"name\": \"Ada\"}" >> bytes >> read >> print
      "\{nope" >> bytes >> read >> print
      [255] >> bytes >> read >> print
      """));
  }

  [Fact]
  public void AQuestionMark_PassesThe400On_InAHandler()
  {
    Assert.Equal("Ada page 3\n'page' must be a whole number, found \"x\"\n", Run("""
      struct User: json.Jsonable { name: string }
      fn create(request: Request): Result[Response, Response] {
        request >> http.body_json? -> user: User
        request >> http.query_int("page")? ?? 1 -> page
        Ok("{user.name} page {page}" >> http.text)
      }
      fn body(request: Request): string { request >> create >> http.either -> r
        r.body >> std.binary.to_text ?? "" }
      http.request(http.Post, "/?page=3") with(body: "\{\"name\": \"Ada\"}" >> bytes) >> body >> print
      http.request(http.Post, "/?page=x") with(body: "\{\"name\": \"Ada\"}" >> bytes) >> body >> print
      """));
  }

  [Fact]
  public void AForm_IsReadAsAQueryIs()
  {
    Assert.Equal("Ok([\"a\": \"1\", \"b\": \"x y!\", \"c\": \"\"])\n400\n", Run("""
      http.request(http.Post, "/") with(body: "a=1&b=x+y%21&c" >> bytes) >> http.body_form >> print
      http.request(http.Post, "/") with(body: "a=%zz" >> bytes) >> http.body_form >> match {
        Ok(_) { "ok" }
        Err(r) { "{r.status}" }
      } >> print
      """));
  }

  [Fact]
  public void ParametersAndHeaders_AreReadTyped()
  {
    Assert.Equal("""
      Ok(7)
      400 'id' must be a whole number, found "abc"
      400 the path has no 'nope'
      Ok(none)
      Ok(2)
      x
      none

      """, Run("""
      fn shown[T](result: Result[T, Response]): string {
        result >> match {
          Ok(v) { "{Ok(v)}" }
          Err(r) { r >> shown_error }
        }
      }
      http.request(http.Get, "/") -> request
      request with(params: ["id": "7"]) >> http.param_int("id") >> shown >> print
      request with(params: ["id": "abc"]) >> http.param_int("id") >> shown >> print
      request >> http.param("nope") >> shown >> print
      request >> http.query_int("page") >> shown >> print
      http.request(http.Get, "/?page=2") >> http.query_int("page") >> shown >> print
      request with(headers: ["content-type": "x"]) >> http.header("Content-Type") >> print
      request >> http.header("Accept") >> print
      """));
  }

  [Fact]
  public void Cookies_AreReadAndSet_EachOnALineOfItsOwn()
  {
    Assert.Equal("""
      ["a": "1", "b": "two"]
      HTTP/1.1 200 OK
      connection: close
      content-length: 2
      content-type: text/plain; charset=utf-8
      set-cookie: seen=7; Path=/; HttpOnly; SameSite=Lax
      set-cookie: x=1; Path=/app; Domain=example.com; Max-Age=60; Secure; SameSite=Strict
      set-cookie: old=; Path=/; Max-Age=0; HttpOnly; SameSite=Lax

      hi

      """, Run("""
      http.request(http.Get, "/") with(headers: ["cookie": "a=1; b = two"]) >> http.cookies >> print
      "hi" >> http.text
        >> http.with_cookie(Cookie(name: "seen", value: "7"))
        >> http.with_cookie(Cookie(name: "x", value: "1", path: "/app", domain: "example.com", max_age: 60,
          http_only: false, secure: true, same_site: http.Strict))
        >> http.without_cookie("old", "/")
        >> sent >> print
      """));
  }

  [Fact]
  public void Cors_AnswersPreflights_AndMarksAnswersForAllowedOrigins()
  {
    Assert.Equal("""
      204 https://a.example GET, POST, PUT, PATCH, DELETE, OPTIONS x-token
      200 https://a.example origin
      200 none none
      200 none none

      """, Run("""
      fn hello(_request: Request): Response { "hi" >> http.text }
      hello >> http.cors(["https://a.example"]) -> app
      fn show(r: Response): string {
        r >> header_of("access-control-allow-origin") -> origin
        r >> header_of("vary") -> vary
        "{r.status} {origin} {vary}"
      }
      http.request(http.Options, "/") with(headers: ["origin": "https://a.example",
        "access-control-request-method": "POST", "access-control-request-headers": "x-token"]) >> app -> preflight
      preflight >> header_of("access-control-allow-origin") -> origin
      preflight >> header_of("access-control-allow-methods") -> methods
      preflight >> header_of("access-control-allow-headers") -> headers
      "{preflight.status} {origin} {methods} {headers}" >> print
      http.request(http.Get, "/") with(headers: ["origin": "https://a.example"]) >> app >> show >> print
      http.request(http.Get, "/") with(headers: ["origin": "https://b.example"]) >> app >> show >> print
      http.request(http.Get, "/") >> app >> show >> print
      """));
  }

  [Fact]
  public void Logged_WritesALinePerRequest_AndPassesTheAnswerOn()
  {
    var output = new StringWriter { NewLine = "\n" };
    var error = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(Uses + """
      fn hello(_request: Request): Response { "hi" >> http.text >> http.with_status(201) }
      hello >> http.logged -> app
      http.request(http.Get, "/users/7") >> app -> response
      response.status >> print
      """, output, error);
    Assert.Empty(errors);
    Assert.Equal("201\n", output.ToString());
    Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z INFO  http: GET /users/7 status=201 ms=\d+\.\d\n$",
      error.ToString().Replace("\r\n", "\n"));
  }

  // logged_to logs through the logger given, an answer of 500 or more as
  // an error.
  [Fact]
  public void LoggedTo_WritesThroughTheLoggerGiven()
  {
    var output = Run("""
      use std.log
      fn failing(_request: Request): Response { "no" >> http.text >> http.with_status(503) }
      log.Logger(sink: log.Stdout, time: false, format: log.Json) -> logger
      failing >> http.logged_to(logger) -> app
      http.request(http.Post, "/jobs") >> app -> _
      """);
    Assert.Matches("""^\{"level":"error","msg":"POST /jobs","status":503,"ms":\d+\.\d\}\n$""", output);
  }
}
