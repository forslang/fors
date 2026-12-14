---
title: "Web servers"
description: "std.http: handlers, routes, JSON, stages and serving."
---

A web server in Fors is a set of functions from a `Request` to a `Response`.
Both are plain data, so a handler is tested by calling it, with no server
running.

## Handlers and routes

A handler takes the request and gives the response. A router sends each
request to the handler for its method and path:

```fors
use std.http
use std.http.{Method, Request, Response}

fn home(_request: Request): Response { "Hello from Fors" >> http.text }

fn user(request: Request): Response {
  request.params >> get("id") ?? "?" -> id
  "user {id}" >> http.text
}

http.router()
  >> http.route("GET /", home)
  >> http.route("GET /users/:id", user)
  -> app

http.request(Get, "/users/42") >> http.dispatch(app) -> response
response.status >> print
response.body >> std.binary.to_text ?? "" >> print
```

```text title="Output"
200
user 42
```

A pattern is a method and a path, `"GET /users/:id"`, or a path alone for
any method, `"/health"`:

- `:id` matches one segment, and the request's `params` holds what it
  matched (`["id": "42"]`);
- `*path` at the end matches every segment left, none too (`/files/*path`
  gives `["path": "docs/a.txt"]`);
- anything else must be written as it is.

Where several routes match, the most specific answers, whatever order they
were added in: `/users/me` before `/users/:id`, `:id` before `*path`, a
route with a method before one without. No route for the path gives a 404,
and a route for the path but not the request's method a 405 that says which
methods there are.

A router with a pattern that makes no sense (`users` without its `/`, two
wildcards of one name, `*path` before the end) or the same route twice
stops the program as it starts, so the mistake shows at once.

## Responses

`http.text`, `http.html` and `http.json` make a response from text or a
value, `http.not_found()`, `http.bad_request(message)` and
`http.redirect(location)` the usual ones, and `with_status` and
`with_header` change one:

```fors
use std.http
use std.json

struct User: json.Jsonable { id: int, name: string }

fn created(user: User): http.Response {
  user >> http.json >> http.with_status(201) >> http.with_header("location", "/users/{user.id}")
}

created(User(id: 7, name: "Ada")).headers >> print
```

```text title="Output"
["content-type": "application/json", "location": "/users/7"]
```

`http.json` takes anything Jsonable: your own types, lists and maps of
them. A request's body is bytes: `http.body_text` reads it as text, and
`json.decode` turns that into your type.

## Stages

A step that may stop a request (checking a login, reading a body) gives a
`Result[Request, Response]`: the request to go on with, or the response to
send. `?>>` chains them, and `http.either` takes the response at the end:

```fors fragment
fn signed_in(request: Request): Result[Request, Response] {
  if request.headers >> has("authorization") { Ok(request) }
  else { Err("sign in first" >> http.text >> http.with_status(401)) }
}

fn guarded(request: Request): Response {
  request >> signed_in ?>> http.dispatch(app) >> http.either
}
```

## Reading requests

A handler reads what came with a request through functions that give a
`Result` whose `Err` is a 400 response saying what was wrong, so `?` passes it
on from a handler giving a `Result[Response, Response]`:

```fors
use std.http
use std.http.{Request, Response}
use std.json

struct User: json.Jsonable { name: string, age: int }

fn create(request: Request): Result[Response, Response] {
  request >> http.body_json? -> user: User
  request >> http.query_int("page")? ?? 1 -> page
  Ok("{user.name} is {user.age}, page {page}" >> http.text)
}

fn answer(request: Request): string {
  request >> create >> http.either -> response
  response.body >> std.binary.to_text ?? "" -> body
  "{response.status} {body}"
}

http.request(http.Post, "/users?page=2") with(body: "\{\"name\": \"Ada\", \"age\": 36}" >> bytes)
  >> answer >> print
http.request(http.Post, "/users") with(body: "\{\"name\": \"Ada\"}" >> bytes) >> answer >> print
```

```text title="Output"
200 Ada is 36, page 2
400 the body isn't what was wanted: age is missing
```

- `http.body_json` reads the body as the Jsonable type wanted where it is
  used, `http.body_form` an HTML form's fields, `http.body_text` text.
- `http.param("id")` and `http.param_int("id")` read what the route matched,
  `http.query_int("page")` a query parameter (none when it isn't given), and
  `http.header("Content-Type")` a header in any case.
- `http.cookies(request)` gives the cookies sent, and
  `response >> http.with_cookie(http.Cookie(name: "session", value: id))` sets
  one (`HttpOnly` and `SameSite=Lax` by default; `max_age`, `secure`, `path`
  and `domain` too). `http.without_cookie(name, path)` removes one.
- `request.remote` is the address the request came from (`203.0.113.7`).
  Behind proxies (a load balancer, Traefik, a CDN) that is the nearest
  proxy's, and `request >> http.client_address(1)` gives the client's: each
  proxy adds the address it got the request from to `X-Forwarded-For`, and
  the client is the address that many from the header's end. Give the number
  of proxies there are, since one more would take an address a client wrote
  into the header itself; `0` is `request.remote`.

## Middleware

A handler is an `http.Handler`, a `fn(Request): Response`, so middleware is a
function from one handler to another, piped one after another:

```fors fragment
app >> http.handler >> http.logged >> http.cors(["https://example.com"]) -> served
http.Server(port: 8080) >> http.serve(served) -> _
```

`http.logged` logs each request through [std.log](../logging/)'s default
logger, named `http`: `INFO  http: GET /users/7 status=200 ms=1.4`, an answer
of 500 or more as an error. `http.logged_to(logger)` logs through a logger of
your own.
`http.cors` lets the origins given (`["*"]` for any) read the answers from a
browser, answering the browser's preflight requests itself.

## Serving

`http.serve` listens on a port and answers every request with a handler,
each connection in a task of its own; `http.handler` makes one of a router:

```fors fragment
http.Server(port: 8080) >> http.serve(app >> http.handler) -> _
```

A runtime error in a handler is answered with a 500 and logged as an error,
and the server goes on. The server logs where it listens, and why it can't
start, through [std.log](../logging/)'s default logger, named `http`. Files go out with `http.file`:
`request >> http.file("public") ?? http.not_found()`.

A server that keeps state between requests uses `http.serve_state`, which
carries the state from one request to the next instead of a mutable global;
see [Tasks and channels](../../experimental/tasks/).

## Stopping

On SIGTERM, which `docker stop` and service managers send, or SIGINT
(Ctrl+C), a server stops gracefully:

- it takes no new connections;
- it closes connections that are waiting for their next request;
- requests it is answering finish, with `connection: close`;
- `http.serve` (and `serve_state`) returns `Ok(none)`, so the code after it
  runs and the program ends as it would.

A second signal ends the program at once, and so does a request still
running ten seconds after the first. A program that isn't serving ends at
once on either signal, with exit code 143 or 130.

Stop what else the program runs after `serve` returns: a task waiting for
messages for ever would keep its scope open.

```fors fragment
tasks.scope(fn(scope) {
  scope >> cache.start("pages", 1000) -> pages
  http.Server(port: 8080) >> http.serve(app(pages) >> http.handler) -> _
  pages >> cache.stop
})
```
