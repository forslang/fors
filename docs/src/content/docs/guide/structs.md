---
title: "Structs"
description: "Records with named fields and value semantics."
---

## Declaring and making

A struct has named fields, each with a type and maybe a default. It is made like a call, with
every field named:

```fors
struct Point { x: int, y: int = 0 }

Point(x: 3) -> p
p >> print
p.x >> print
```

```text title="Output"
Point(x: 3, y: 0)
3
```

Struct names start with a capital letter, which is how a type stands out from a function.
Fields can be given in any order, and a struct prints as the code that makes it.

A default is a value, never code to run: a literal, or a list, map, tuple, struct or enum case
made of them. So a struct can hold another with its defaults:

```fors
struct Counter { count: int = 0, step: int = 1 }

struct Page { left: Counter = Counter(), right: Counter = Counter(step: 2) }

Page() >> print
```

```text title="Output"
Page(left: Counter(count: 0, step: 1), right: Counter(count: 0, step: 2))
```

A default that would make its own struct again for ever, such as `next: Node? = Node()`, is an
error; `Node(next: none)` gives the field that leads back, so it finishes.

## Changing a copy

`with` makes a copy with some fields changed. The original stays as it was:

```fors
struct Point { x: int, y: int }

Point(x: 1, y: 2) -> p
p with(y: 5) -> moved

p >> print
moved >> print
```

```text title="Output"
Point(x: 1, y: 2)
Point(x: 1, y: 5)
```

On a `mut` variable, a field can be assigned directly; it means the same as a `with`:

```fors
struct Point { x: int, y: int }

Point(x: 1, y: 2) -> mut p
10 => p.x
p >> print
```

```text title="Output"
Point(x: 10, y: 2)
```

## Functions on structs

There are no methods. A function takes the struct first, so the pipe reads like one:

```fors
struct Point { x: int, y: int }

fn length_squared(p: Point): int { p.x * p.x + p.y * p.y }

Point(x: 3, y: 4) >> length_squared >> print
```

```text title="Output"
25
```

## Copying fields in

`..Other` in a struct's declaration copies another struct's fields in. When making one, `..value`
fills the fields from another struct value, and `without(…)` leaves fields out:

```fors
struct Article { id: int, title: string, body: string }
struct Summary { ..Article without(body) }

Article(id: 1, title: "Flow", body: "…") -> article
Summary(..article without(body)) >> print
```

```text title="Output"
Summary(id: 1, title: "Flow")
```

## Generic structs

A struct can take type parameters, worked out from the values it is made with:

```fors
struct Box[T] { value: T }

Box(value: 1) >> print
Box(value: "a") >> print
```

```text title="Output"
Box(value: 1)
Box(value: "a")
```

A type parameter the values leave open, such as the items of an empty list
or a `none`, takes the type wanted where the struct is made: a written type,
a function's return type, or a parameter's.

```fors
struct Queue[T] { items: [T], first: T? = none }

Queue(items: []) -> waiting: Queue[string]
waiting with(items: ["a"]) >> print
```

```text title="Output"
Queue(items: ["a"], first: none)
```
