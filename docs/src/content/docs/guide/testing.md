---
title: "Testing"
description: "test blocks, assertions and fors test."
---

## test blocks

Tests live next to the code they test. A `test` block has a name and a body:

```fors
fn double(n: int): int { n * 2 }

test "doubles a number" {
  21 >> double >> assert_eq(42)
}

test "doubles zero" {
  assert(0 >> double == 0)
}
```

`assert_eq(actual, expected)` fails when the two differ and shows both, marking where they
start to differ. `assert(condition)` fails when the condition is false. A failure fails only its
own test; the others still run.

Tests don't run the file's top-level code, so a test can't use a value only the top-level code
binds. Bind it inside the test, or have a function give it.

JSON or other text full of quotes and braces is easiest as a raw `r"""` block, which holds both as
written (see [text](../text/)):

```fors fragment
r"""
  {"title": "Dune", "year": 1965}
  """ -> body
```

## Running them

`fors test` runs the tests of every `.fors` file under the current folder, or of the files and
folders given:

```sh
fors test
```

```text title="Output"
main.fors
  ✓ doubles a number
  ✓ doubles zero
2 tests in 1 file: 2 passed, 0 failed
```

Give files or folders to test only those, and `--filter` to run only the tests whose names hold
some text (`--exact` for the test named exactly that):

```sh
fors test day1.fors
fors test --filter "doubles zero" --exact
```

`fors run` leaves tests out.

## Sample input

A `"""` text block keeps sample input readable in a test:

```fors
use std.lists
use std.strings

fn total(input: string): int {
  input >> strings.lines >> lists.map(fn(line) { line >> int }) >> lists.sum
}

test "adds the sample" {
  """
  1
  2
  3
  """ >> total >> assert_eq(6)
}
```

## Code that calls an HTTP server

`http.serving(handler, work)` starts a server on this machine for as long as
`work` runs, answering with `handler`, and gives back what `work` gave and the
requests that arrived. `work` gets the server's base URL
(`http://127.0.0.1:` and a free port), so code that takes its server's URL
can be pointed at it, and tests running side by side never meet:

```fors
use std.http
use std.http.{Get, Request, Response}

fn forecast(base: string): Result[string, string] {
  http.Call(method: Get, url: "{base}/api/forecast", headers: ["user-agent": "my-app"]) >> http.send >> match {
    Ok(response) {
      if response.status == 404 { Err("out of bounds") } else { response.body >> std.binary.to_text }
    }
    Err(error) { Err(error.message) }
  }
}

fn answer(request: Request): Response {
  request.path >> match {
    "/api/forecast" { "out of bounds" >> http.text >> http.with_status(404) }
    _ { http.not_found() }
  }
}

test "a 404 is out of bounds" {
  http.serving(answer, fn(base) { base >> forecast }) -> (got, requests)
  assert_eq(got, Err("out of bounds"))
  assert_eq(requests >> length, 1)
  requests >> get(0) >> expect("a request") -> request
  assert_eq(request >> http.header("user-agent"), "my-app")
}
```

The handler is an ordinary `fn(Request): Response`, so it can answer
each path differently, with any status, headers and body. Each connection is
answered once and closed. When `work` stops with a runtime error, the server
is stopped first and the error goes on, so check what came back after
`serving` returns, not inside `work`.

## In the editor

With the VS Code extension, each test has a "▶ Run test" link above it, and failures show up in
the Problems panel.
