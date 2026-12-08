namespace Fors.Tests;

// std.http's router: routes from a method and a path pattern to a handler,
// the most specific answering, what the pattern matched in the request's
// params, 404 and 405 when nothing fits.
public class HttpRouterTests
{
  private const string Uses = "use std.http\nuse std.http.{Method, Request, Response}\n";

  // A handler showing what it got, and the routes the tests ask.
  private const string App = """
    fn show(name: string): fn(Request): Response {
      fn(request) { "{name} {request.params}" >> http.text }
    }

    fn answer(app: http.Router, method: Method, target: string): string {
      http.request(method, target) >> http.dispatch(app) -> response
      response.body >> std.binary.to_text ?? "" -> body
      "{response.status} {body}"
    }

    """;

  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(Uses + App + source, output);
    Assert.Empty(errors);
    return output.ToString();
  }

  private static string Failure(string source)
  {
    var errors = Pipeline.Run(Uses + App + source, new StringWriter());
    return Assert.Single(errors).Message;
  }

  [Fact]
  public void ARequest_GoesToItsRoute_WithWhatThePatternMatched()
  {
    const string source = """
      http.router()
        >> http.route("GET /", show("home"))
        >> http.route("GET /users/:id", show("user"))
        >> http.route("GET /users/:id/posts/:post", show("post"))
        -> app
      answer(app, Get, "/") >> print
      answer(app, Get, "/users/42") >> print
      answer(app, Get, "/users/42/posts/7") >> print
      answer(app, Get, "/users/a%20b/") >> print
      """;

    Assert.Equal("""
      200 home [:]
      200 user ["id": "42"]
      200 post ["id": "42", "post": "7"]
      200 user ["id": "a b"]

      """, Run(source));
  }

  [Fact]
  public void TheMostSpecificRoute_Answers_WhateverTheOrder()
  {
    const string source = """
      http.router()
        >> http.route("/*path", show("rest"))
        >> http.route("GET /users/:id", show("user"))
        >> http.route("/users/:id", show("any method"))
        >> http.route("GET /users/me", show("me"))
        >> http.route("GET /users/*path", show("users rest"))
        -> app
      answer(app, Get, "/users/me") >> print
      answer(app, Get, "/users/42") >> print
      answer(app, Post, "/users/42") >> print
      answer(app, Get, "/users/42/x") >> print
      answer(app, Get, "/elsewhere/deep") >> print
      """;

    Assert.Equal("""
      200 me [:]
      200 user ["id": "42"]
      200 any method ["id": "42"]
      200 users rest ["path": "42/x"]
      200 rest ["path": "elsewhere/deep"]

      """, Run(source));
  }

  [Fact]
  public void ARest_TakesEverySegmentLeft_NoneToo()
  {
    const string source = """
      http.router() >> http.route("/files/*path", show("files")) -> app
      answer(app, Get, "/files/a/b%2Fc") >> print
      answer(app, Get, "/files") >> print
      answer(app, Get, "/file") >> print
      """;

    Assert.Equal("""
      200 files ["path": "a/b/c"]
      200 files ["path": ""]
      404 not found

      """, Run(source));
  }

  [Fact]
  public void NoRoute_IsANotFound_AndTheWrongMethodANotAllowed()
  {
    const string source = """
      http.router()
        >> http.route("GET /users", show("list"))
        >> http.route("POST /users", show("add"))
        >> http.route("GET /users/:id", show("user"))
        -> app
      http.request(Delete, "/users") >> http.dispatch(app) -> refused
      refused.status >> print
      refused.headers >> get("allow") ?? "" >> print
      answer(app, Get, "/nope") >> print
      answer(app, Get, "/users/1/2") >> print
      """;

    Assert.Equal("405\nGET, POST\n404 not found\n404 not found\n", Run(source));
  }

  [Fact]
  public void TheRouter_IsAHandler_ForServe()
  {
    const string source = """
      http.router() >> http.route("GET /:name", show("hello")) >> http.handler -> handler
      http.request(Get, "/sam") >> handler -> response
      response.body >> std.binary.to_text ?? "" >> print
      """;

    Assert.Equal("hello [\"name\": \"sam\"]\n", Run(source));
  }

  [Theory]
  [InlineData("users", "'users' isn't a route: write \"GET /path\" or \"/path\"")]
  [InlineData("GET users", "'GET users' isn't a route: its path starts with '/'")]
  [InlineData("/files/*path/more", "'/files/*path/more': *path takes every segment left, so it goes last")]
  [InlineData("/users/:", "'/users/:': '' isn't a wildcard's name")]
  [InlineData("/users/:a-b", "'/users/:a-b': 'a-b' isn't a wildcard's name")]
  [InlineData("/:id/:id", "'/:id/:id' names a wildcard twice")]
  public void ABadPattern_StopsTheProgram(string pattern, string message)
  {
    Assert.Equal(message, Failure($"http.router() >> http.route(\"{pattern}\", show(\"x\")) -> _app"));
  }

  [Fact]
  public void TheSameRouteTwice_StopsTheProgram()
  {
    Assert.Equal("'GET /users/:name' is routed already, by 'GET /users/:id'", Failure("""
      http.router()
        >> http.route("GET /users/:id", show("a"))
        >> http.route("/users/:id", show("b"))
        >> http.route("GET /users/:name", show("c"))
        -> _app
      """));
  }
}
