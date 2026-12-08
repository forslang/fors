---
title: "Traits and derives"
description: "Traits, impls, and deriving them."
---

:::caution[Experimental]
Traits work on both backends and the standard library is built on them, but the details may
still change.
:::

Generic code can say "any `T`", but often it needs "any `T` that can do this". A **trait** names
what a type can do, as a set of functions over `Self`, the type that implements it.

## Declaring and implementing

```fors
trait Describe {
  fn describe(value: Self): string
}

struct Cat { name: string }

impl Describe for Cat {
  fn describe(c: Cat): string { "a cat called {c.name}" }
}

impl Describe for int {
  fn describe(n: int): string { "the number {n}" }
}

Cat(name: "Mio") >> describe >> print
7 >> describe >> print
```

```text title="Output"
a cat called Mio
the number 7
```

There are no methods: a trait's functions are ordinary functions that take the value first, so
they are called through the pipe like any other. `describe` is one name with an implementation
per type, and which one runs is decided when the program is compiled.

An `impl` lives in the module that declares the trait or the one that declares the type, so two
modules can never give conflicting answers.

## Traits on type parameters

A type parameter can require traits, written after a colon, several joined with `+`:

```fors
trait Describe {
  fn describe(value: Self): string
}

impl Describe for int {
  fn describe(n: int): string { "#{n}" }
}

fn describe_all[T: Describe](items: [T]): [string] {
  items >> for item { item >> describe }
}

[1, 2, 3] >> describe_all >> print
```

```text title="Output"
["#1", "#2", "#3"]
```

Calling `describe_all` with a list of a type that doesn't implement `Describe` is a compile error
at the call.

## Default bodies

A trait's function may have a body, which an impl gets when it leaves the function out. An impl
that writes it overrides it.

```fors
trait Describe {
  fn describe(value: Self): string
  fn shout(value: Self): string { (value >> describe) ++ "!" }
}

struct Cat { name: string }

impl Describe for Cat {
  fn describe(c: Cat): string { c.name }
}

Cat(name: "Mio") >> shout >> print
```

```text title="Output"
Mio!
```

## Ordered and Number

The prelude has two traits of its own.

**`Ordered`** is what `<`, `sort`, `min` and `max` need. Ints, floats, text, bools, and tuples and
lists of ordered values are ordered. Your own structs and enums are ordered once they **derive**
it, written after the type's name:

```fors
use std.lists

struct Version: Ordered { major: int, minor: int }
enum Level: Ordered { Low, Medium, High }

[Version(major: 1, minor: 2), Version(major: 0, minor: 9)] >> lists.sort >> print
(High > Low) >> print
[High, Low, Medium] >> lists.max >> print
```

```text title="Output"
[Version(major: 0, minor: 9), Version(major: 1, minor: 2)]
true
High
```

A derived order compares the fields in the order they are declared, and an enum's cases in the
order they are written. Deriving is opt-in, so a type is never sortable by accident. For another
order, write it by hand with `impl Ordered for Card { fn compare(a: Card, b: Card): int { … } }`.

**`Number`** is for `int` and `float`. It gives `+`, `-`, `*`, `/` and `%` on a `T`, and `zero()`,
whose type comes from where it goes:

```fors
fn total[T: Number](numbers: [T]): T {
  zero() -> mut sum: T
  numbers >> for n { sum + n => sum }
  sum
}

[1, 2, 3] >> total >> print
[0.5, 0.25] >> total >> print
```

```text title="Output"
6
0.75
```

## Deriving

Any trait whose functions all have default bodies can be derived: `struct P: Show` means
`impl Show for P {}`. Combined with [reflection](../reflection/), a default body can be written
once for every struct and enum.

The standard library's `json.Jsonable` is derived this way:

```fors
use std.json

struct Article: json.Jsonable {
  title: string
  @json.Key(name: "tags") labels: [string] = []
  draft: bool = false
}

Article(title: "Flow", labels: ["intro"]) -> article
article >> json.encode -> text
text >> print

text >> json.decode -> back: Result[Article, json.JsonError]
back >> print
```

```text title="Output"
{"draft":false,"tags":["intro"],"title":"Flow"}
Ok(Article(title: "Flow", labels: ["intro"], draft: false))
```

`@json.Key` is an [attribute](../reflection/) that changes a field's key. It can also leave a
field out when it equals its default (`omit_default: true`) or never write it (`skip: true`).

`@json.Names` styles every name of a struct or enum at once, which is handy when an API's JSON
uses another convention than Fors's `snake_case` fields and `PascalCase` cases. `fields` styles
a struct's fields (and a case's named values), `cases` an enum's cases. The styles are
`json.Camel`, `json.Pascal`, `json.Snake`, `json.Kebab` and `json.Upper`. A field's or case's
own `@json.Key(name: …)` still wins:

```fors
use std.json

@json.Names(cases: json.Snake)
enum Code: json.Jsonable { InvalidRequest, NotFound }

@json.Names(fields: json.Camel)
struct ApiError: json.Jsonable {
  code: Code
  error_message: string
}

ApiError(code: NotFound, error_message: "no such user") >> json.encode >> print
```

```text title="Output"
{"code":"not_found","errorMessage":"no such user"}
```

### Generic types

A struct or enum with type parameters can derive a trait too. Each type parameter must then
have the trait as well, as in Rust: `struct Page[T]: json.Jsonable` means
`impl[T: json.Jsonable] json.Jsonable for Page[T] {}`, so a page of anything Jsonable is
Jsonable:

```fors
use std.json

struct Article: json.Jsonable { title: string }
struct Page[T]: json.Jsonable { items: [T], total: int }

Page(items: [Article(title: "Flow")], total: 1) >> json.encode >> print
Page(items: [1, 2, 3], total: 3) >> json.encode >> print
```

```text title="Output"
{"items":[{"title":"Flow"}],"total":1}
{"items":[1,2,3],"total":3}
```

A `Page` of something that isn't Jsonable is a compile error where it is used.

## Writing your own derive

A default body that reads `Self` while compiling is written out for each type that derives the
trait. This one describes any struct by its fields:

```fors
use std.reflect
use std.strings

trait Describe {
  fn describe(value: Self): string {
    reflect.fields(Self) >> for field {
      "{field.name}: {value >> reflect.get(field)}"
    } -> parts
    "{reflect.name(Self)}({parts >> strings.join(", ")})"
  }
}

struct Point: Describe { x: int, y: int }
struct User: Describe { name: string, admin: bool = false }

Point(x: 1, y: 2) >> describe >> print
User(name: "Ada") >> describe >> print
```

```text title="Output"
Point(x: 1, y: 2)
User(name: Ada, admin: false)
```

A mistake in a copy is reported at the derive, with the place in the default body beside it.

## Not yet

- Trait objects: a list holding values of different types that share a trait.
- Associated types.
