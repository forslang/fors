namespace Fors.Tests;

// std.http.serving: a server for the length of a call, answering as a test
// says, for testing client code; the requests that arrived come back.
public class HttpServingTests
{
  // A client as a program writes one, with its base URL given, and tests of
  // it; LlvmTests runs them natively too.
  public const string ClientTests = """
    use std.http
    use std.http.{Get, Request, Response}

    pub fn forecast(base: string): Result[string, string] {
      http.Call(method: Get, url: "{base}/api/forecast?lat=59.3&lon=18.0", headers: ["user-agent": "weather-test"])
        >> http.send >> match {
        Ok(r) {
          if r.status == 404 { Err("out of bounds") } else r.status != 200 { Err("status {r.status}") } else {
            r.body >> std.binary.to_text
          }
        }
        Err(e) { Err(e.message) }
      }
    }

    fn answer(request: Request): Response {
      request.path >> match {
        "/api/forecast" { "out of bounds" >> http.text >> http.with_status(404) }
        _ { http.not_found() }
      }
    }

    test "a 404 out of bounds" {
      http.serving(answer, fn(base) { base >> forecast }) -> (got, requests)
      assert_eq(got, Err("out of bounds"))
      assert_eq(requests >> length, 1)
      requests >> get(0) >> expect("a request") -> first
      assert_eq(first.query >> get("lat"), "59.3")
      assert_eq(first >> http.header("user-agent"), "weather-test")
    }

    test "a 503" {
      http.serving(fn(_r) { "busy" >> http.text >> http.with_status(503) }, fn(base) { base >> forecast }) -> (got, _)
      assert_eq(got, Err("status 503"))
    }

    test "two calls" {
      http.serving(fn(r) { r.path >> http.text }, fn(base) { [base >> forecast, base >> forecast] }) -> (got, requests)
      assert_eq(got, [Ok("/api/forecast"), Ok("/api/forecast")])
      assert_eq(requests >> length, 2)
    }

    test "a handler that fails answers 500" {
      http.serving(fn(_r) { "boom" >> todo }, fn(base) { base >> forecast }) -> (got, _)
      assert_eq(got, Err("status 500"))
    }

    test "a request knows the address it came from, and the client's behind proxies" {
      fn(r: Request) { "{r.remote} {r >> http.client_address(1)} {r >> http.client_address(2)} {r >> http.client_address(5)}" >> http.text }
        -> answer
      http.Call(method: Get, url: "", headers: ["x-forwarded-for": "6.6.6.6, 198.51.100.2 ,203.0.113.7"]) -> call
      http.serving(answer, fn(base) {
        [call with(url: base), call with(url: base, headers: [:])] >> std.lists.map(fn(c) {
          c >> http.send ?>> then r { r.body >> std.binary.to_text ?? "" } ?? "failed"
        })
      }) -> (got, requests)
      assert_eq(got, ["127.0.0.1 203.0.113.7 198.51.100.2 6.6.6.6", "127.0.0.1 127.0.0.1 127.0.0.1 127.0.0.1"])
      assert_eq(requests >> std.lists.map(fn(r) { r.remote }), ["127.0.0.1", "127.0.0.1"])
      assert_eq(http.request(Get, "/") >> http.client_address(1), "")
    }
    """;

  [Fact]
  public void ClientTests_PassOnTheVm()
  {
    var result = Pipeline.Test(ClientTests, null);
    Assert.Empty(result.Diagnostics);
    Assert.Equal(5, result.Tests.Count);
    Assert.All(result.Tests, test => Assert.True(test.Passed, $"{test.Name}: {test.Failure?.Message}"));
  }

  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output);
    Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.Span.Start.Line}: {e.MessageWithHint}")));
    return output.ToString();
  }

  [Fact]
  public void TheRequests_ComeBackInOrder_WithWhatWasSent()
  {
    const string source = """
      use std.http
      use std.http.{Post, Request}
      fn echo(r: Request): http.Response { "{r.method >> http.method_name} {r.path}" >> http.text }
      http.serving(echo, fn(base) {
        "{base}/one?a=1" >> http.get ?>> then r { r.body >> std.binary.to_text ?? "" } >> print
        bytes("hi") >> http.post("{base}/two", "text/plain") ?>> then r { r.status } >> print
        http.Call(method: Post, url: "{base}/three", headers: ["X-Key": "k"]) >> http.send ?>> then r { r.status } >> print
        base
      }) -> (base, requests)
      (base >> std.strings.starts_with("http://127.0.0.1:")) >> print
      requests >> for r { "{r.method >> http.method_name} {r.path} {r.query} {r.body >> std.binary.to_text ?? ""} {r >> http.header("x-key") ?? "-"} {r >> http.header("user-agent") ?? "-"}" } >> for line { line >> print }
      """;
    Assert.Equal(
      "Ok(\"GET /one\")\nOk(200)\nOk(200)\ntrue\n"
      + "GET /one [\"a\": \"1\"]  - fors\n"
      + "POST /two [:] hi - fors\n"
      + "POST /three [:]  k fors\n",
      Run(source));
  }

  [Fact]
  public void AFailureInTheWork_StopsTheServer_AndGoesOn()
  {
    const string source = """
      use std.http
      use std.panics
      fn() {
        http.serving(fn(_r) { http.text("x") }, fn(base) {
          "{base}/" >> http.get -> _
          "out" >> todo
        })
      } >> panics.recover -> outcome
      outcome ?>> then r { r.0 } >> match {
        Ok(_) { "no error" }
        Err(panic) { panic.message }
      } >> print
      "after" >> print
      """;
    Assert.Equal("not implemented yet: out\nafter\n", Run(source));
  }

  [Fact]
  public void ServersSideBySide_GetPortsOfTheirOwn()
  {
    const string source = """
      use std.http
      http.serving(fn(_r) { http.text("outer") }, fn(outer) {
        http.serving(fn(_r) { http.text("inner") }, fn(inner) {
          ["{outer}/" >> http.get, "{inner}/" >> http.get] >> for got { got ?>> then r { r.body >> std.binary.to_text ?? "" } }
          -> bodies
          (bodies, outer != inner)
        })
      }) -> ((answers, requests_inner), requests_outer)
      answers >> print
      (requests_inner >> length, requests_outer >> length) >> print
      """;
    Assert.Equal("([Ok(\"outer\"), Ok(\"inner\")], true)\n(1, 1)\n", Run(source));
  }
}
