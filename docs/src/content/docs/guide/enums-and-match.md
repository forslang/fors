---
title: "Enums and match"
description: "Sum types and pattern matching."
---

## Enums

An enum is a value that is one of several cases. A case can hold values, by position or by name:

```fors
enum Shape {
  Dot,
  Circle(int),
  Rect(width: int, height: int),
}

[Dot, Circle(2), Rect(width: 3, height: 4)] >> print
```

```text title="Output"
[Dot, Circle(2), Rect(width: 3, height: 4)]
```

## match

`match` is a stage: the value goes in, and the first arm whose pattern fits gives the result.
Names in a pattern are bound to what they match:

```fors
enum Shape { Dot, Circle(int), Rect(width: int, height: int) }

fn area(shape: Shape): int {
  shape >> match {
    Dot { 0 }
    Circle(r) { 3 * r * r }
    Rect(width, height) { width * height }
  }
}

[Dot, Circle(2), Rect(width: 3, height: 4)] >> for s { s >> area } >> print
```

```text title="Output"
[0, 12, 12]
```

A match must cover every value: leaving out `Dot` above is a compile error that names the case
missing. An arm that can never be reached is a warning.

## Patterns

Patterns can be literals, `_` for anything, names, cases, tuples and lists, nested as deep as
needed:

```fors
fn describe(pair: (int, string)): string {
  pair >> match {
    (0, _) { "zero" }
    (n, "") { "{n} without a name" }
    (n, name) { "{n} called {name}" }
  }
}

[(0, "a"), (2, ""), (3, "x")] >> for p { p >> describe } >> print
```

```text title="Output"
["zero", "2 without a name", "3 called x"]
```

A list pattern matches by length, and `..rest` takes the items in between:

```fors
fn first_and_rest(items: [int]): string {
  items >> match {
    [] { "empty" }
    [only] { "just {only}" }
    [first, ..rest] { "{first}, then {rest}" }
  }
}

[[], [1], [1, 2, 3]] >> for l { l >> first_and_rest } >> print
```

```text title="Output"
["empty", "just 1", "1, then [2, 3]"]
```

### Several patterns for one arm

`|` between patterns makes one arm for all of them. They are tried in order, and the arm's body
runs for whichever fits first:

```fors
enum Method { Get, Head, Post, Delete }

fn route(method: Method, path: [string]): string {
  (method, path) >> match {
    (Get | Head, []) { "home" }
    (Get | Head, ["articles", ..]) | (Get, ["authors", _]) { "app" }
    (Post | Delete, ["articles", id]) { "change {id}" }
    _ { "not found" }
  }
}

route(Head, []) >> print
route(Get, ["authors", "ada"]) >> print
route(Delete, ["articles", "7"]) >> print
route(Post, ["authors", "ada"]) >> print
```

```text title="Output"
home
app
change 7
not found
```

`|` can stand inside other patterns, as `Get | Head` does above. Every pattern of an arm binds the
same names with the same types, since the body can't tell which one matched:

```fors
enum Shape { Circle(radius: int), Square(side: int), Rect(width: int, height: int) }

fn longest_side(shape: Shape): int {
  shape >> match {
    Circle(radius: n) | Square(side: n) { n }
    Rect(width, height) { if width > height { width } else { height } }
  }
}

[Circle(radius: 2), Square(side: 3), Rect(width: 4, height: 5)] >> for s { s >> longest_side } >> print
```

```text title="Output"
[2, 3, 5]
```

A long list of patterns can go over several lines, with the `|` at the end of a line or at the
start of the next. A pattern the ones before it already cover is a warning, as an arm is.

## Result is an enum

The standard library's `Result` is an ordinary enum with two cases, `Ok` and `Err`. See
[Errors with Result](../errors/).
