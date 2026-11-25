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

## Result is an enum

The standard library's `Result` is an ordinary enum with two cases, `Ok` and `Err`. See
[Errors with Result](/guide/errors/).
