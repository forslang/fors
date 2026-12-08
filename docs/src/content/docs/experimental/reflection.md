---
title: "Attributes and reflection"
description: "Attributes on declarations, read while compiling with std.reflect."
---

:::caution[Experimental]
Attributes and `std.reflect` work on both backends, but what reflection can see and do is still
growing.
:::

**Attributes** attach data to declarations. **Reflection** reads a type's fields, cases and
attributes, so a library can handle any struct or enum without code written for each one. All of
it happens while compiling: a function that reflects is written out for each type it is used
with, so nothing is looked up when the program runs.

## Attributes

An attribute is a struct of your own, written with `@` before a declaration:

```fors
struct NotBlank {}
struct Range { min: int = 0, max: int = 100 }

struct User {
  @NotBlank name: string
  @Range(min: 13) age: int
}

User(name: "Ada", age: 36) >> print
```

```text title="Output"
User(name: "Ada", age: 36)
```

An attribute is made like the struct it names, with every field named and any left-out field
taking its default, so `@Range(min: 13)` has `max` 100. It may only hold values: text, numbers,
lists, maps, tuples, structs and cases. Attributes go on structs, enums, fields, cases,
functions, parameters, traits and their functions, impls, type aliases and tests. They change
nothing by themselves; they are there for code that reads them.

## Reading a type's fields

`std.reflect` takes a type parameter as a value. `reflect.fields(T)` is the struct's fields in
order, each with a `name` and a `type`, and `value >> reflect.get(field)` reads that field. A
`for` over the fields is unrolled while compiling, one round per field, and an `if` whose
condition is known while compiling keeps only the branch it takes. So each round only has the
code that fits its field's type. Here is a small validation library:

```fors
use std.reflect
use std.strings

struct NotBlank {}
struct Range { min: int = 0, max: int = 100 }

fn problems[T](value: T): [string] {
  [] -> mut found: [string]
  reflect.fields(T) >> for field {
    if field >> reflect.has(NotBlank) {
      if value >> reflect.get(field) >> strings.trim == "" {
        found >> push("{field.name} is blank") => found
      }
    }
    if field >> reflect.attribute(Range) -> range {
      value >> reflect.get(field) -> n
      if n < range.min || n > range.max {
        found >> push("{field.name} is outside {range.min}..={range.max}") => found
      }
    }
  }
  found
}

struct User {
  @NotBlank name: string
  @Range(min: 13) age: int
}

User(name: " ", age: 7) >> problems >> print
User(name: "Ada", age: 36) >> problems >> print
```

```text title="Output"
["name is blank", "age is outside 13..=100"]
[]
```

`reflect.has(field, A)` says whether a field has an attribute. `reflect.attribute(field, A)` gives
the attribute's value, or none when the field doesn't have it, so a binding `if` reads it.
`strings.trim` is only written out for `name`, since the `NotBlank` branch is dropped for `age`.

Other things to ask about a field: `reflect.has_default(field)` and `reflect.default(field)`. Of
a type: `reflect.name(T)` (a struct or enum as declared, without type arguments, as its values
print: `"Page"` for a `Page[Article]`), `reflect.kind(T)` (`"struct"`, `"enum"` or `"other"`), and
`reflect.has(T, A)` and `reflect.attribute(T, A)` for the type's own attributes.

## Enums

`reflect.cases(T)` is an enum's cases, each with a `name`. `value >> reflect.each_case(T, fn(c) {
… })` writes a `match` with an arm for every case, the function's body written out for each.
Inside it, `reflect.values(c)` is the case's values, and `value >> reflect.get(v)` reads one:

```fors
use std.reflect
use std.strings

enum Shape { Dot, Circle(radius: int), Rect(w: int, h: int) }

fn case_names[T](_value: T): string {
  reflect.cases(T) >> for c { c.name } -> all
  all >> strings.join(" | ")
}

fn label[T](value: T): string {
  value >> reflect.each_case(T, fn(c) {
    reflect.values(c) >> for v { "{v.name}={value >> reflect.get(v)}" } -> parts
    "{c.name}({parts >> strings.join(", ")})"
  })
}

Dot >> case_names >> print
Rect(w: 2, h: 3) >> label >> print
Circle(radius: 4) >> label >> print
```

```text title="Output"
Dot | Circle | Rect
Rect(w=2, h=3)
Circle(radius=4)
```

## Making values

`reflect.make(T, fn(field) { … })` makes a struct, each field the function's body written out for
it. `reflect.make(c, fn(v) { … })` does the same for a case from `reflect.cases`. This one puts
every field with a default back to it:

```fors
use std.reflect

struct Settings { volume: int = 5, theme: string = "dark", name: string }

fn reset[T](value: T): T {
  reflect.make(T, fn(field) {
    if reflect.has_default(field) { reflect.default(field) } else { value >> reflect.get(field) }
  })
}

Settings(volume: 11, theme: "light", name: "desk") >> reset >> print
```

```text title="Output"
Settings(volume: 5, theme: "dark", name: "desk")
```

## Functions

A function the code names is a value reflection can read too. `reflect.attribute(f, A)` reads a
function's attribute, and `reflect.parameters(f)` its parameters:

```fors
use std.reflect

struct Route { path: string }

@Route(path: "/users")
fn list_users(): string { "ada, grace" }

@Route(path: "/about")
fn about(): string { "a small site" }

fn routes(): [string] {
  [list_users, about] >> for handler {
    reflect.attribute(handler, Route) ?? Route(path: "?") -> route
    "{route.path} -> {handler()}"
  }
}

routes() >> for line { line >> print }
```

```text title="Output"
/users -> ada, grace
/about -> a small site
```

## Comptime parameters

A function given as an argument is an ordinary value, so its parameters' names aren't part of
its type. A parameter marked `comptime` takes a value known while compiling, a literal or a
function's name, and the function is copied for each value it is called with, as a generic
function is copied for each type. Its body can then reflect on the function it was given, and
still call it:

```fors
use std.reflect

fn describe[F](comptime handler: F): string {
  reflect.parameters(handler) >> for p { "{p.name}: {reflect.name(p.type)}" } -> parts
  "{reflect.name(handler)}({parts >> std.strings.join(", ")})"
}

fn get_user(id: int, name: string): string { "user {id} {name}" }

"{describe(get_user)} gives {get_user(7, "ada")}" >> print
```

```text title="Output"
get_user(id: int, name: string) gives user 7 ada
```

A plain value given to a comptime parameter is known in the copy, so an `if` on it is decided
while compiling. Only a top-level function's parameters can be `comptime`, and an argument that
isn't known while compiling (a variable) is an error at it.

A parameter written `comptime t: type` takes a type: a struct's or enum's name, a built-in type
(`int`), a type parameter (`T`), or a type found by reflection (`field.type`). Each type gets a
copy, and the parameter only exists while compiling, so nothing is passed when the program runs.
A function can call itself for its fields' types, to walk a type all the way down:

```fors
use std.reflect
use std.strings

fn describe(comptime t: type): string {
  if reflect.kind(t) == "struct" {
    reflect.fields(t) >> for f { "{f.name}: {describe(f.type)}" } -> parts
    "{reflect.name(t)} \{{parts >> strings.join(", ")}}"
  } else {
    reflect.name(t)
  }
}

struct Point { x: int, y: int }
struct Line { from: Point, to: Point, label: string }

describe(Line) >> print
```

```text title="Output"
Line {from: Point {x: int, y: int}, to: Point {x: int, y: int}, label: string}
```

`reflect.call(f, fn(p) { … })` calls the function with the body written out for each of its
parameters, typed for that parameter, as `reflect.make` does for a struct's fields; and
`reflect.returns(f)` is the type it gives. With them a library can call a function it was given
with arguments it works out from the parameters' names and types, which is how
[sluss](https://github.com/forslang/sluss) binds a web handler's parameters.

`reflect.implements(T, Trait)` says whether a type has a trait (derived, written by hand,
through a conditional impl, or given by the language, as `Ordered` and `Number` are), and
`reflect.arguments(T)` gives a type's type arguments (`Result[User, ApiError]` gives `User` and
`ApiError`). Together with `compile_error` they let a library check what it was given and say
what is missing at the program's own line, rather than fail somewhere inside the library.

`reflect.compile_error(message)` stops compiling with the message, reported at the call that
asked for the copy, when the copy keeps it. Put it in an `if` decided while compiling, so a
library can check what it was given:

```fors fragment
fn route[F](comptime pattern: string, comptime handler: F): string {
  reflect.parameters(handler) >> for p { p.name } -> names
  if !(names >> has("id")) { reflect.compile_error("the handler for {pattern} takes no 'id'") }
  …
}
```

A type given to `comptime t: type` is also `t` in the function's types, and a `_` in the
return type of a function read while compiling is what each copy's body gives. What follows a
`return` worked out while compiling is left out of the copy, so a search over a type's fields
can return from inside the unrolled loop and put the error after it. Together they give a
field by its name, typed as the field is, refusing a name the struct doesn't have:

```fors
use std.reflect

struct Getter[T, U] { name: string, get: fn(T): U }

fn start(comptime t: type): Getter[t, none] { Getter(name: "", get: fn(_v: t) { none }) }

fn field[T, X](_from: Getter[T, X], comptime name: string): Getter[T, _] {
  reflect.fields(T) >> for f {
    if f.name == name { return Getter(name: name, get: fn(v: T) { v >> reflect.get(f) }) }
  }
  reflect.compile_error("{reflect.name(T)} has no field '{name}'")
}

struct User { name: string, age: int }

start(User) >> field("age") -> age
"{age.name} is {User(name: "Ada", age: 36) >> age.get}" >> print
```

```text title="Output"
age is 36
```

`start(User)` is a `Getter[User, none]`, and `field("age")` a `Getter[User, int]`: the `_` is the
type of the field it found. A `_` is only allowed where a function reads types while compiling,
since only a copy can say what it is.

A mistake a copy makes is reported at the call that asked for it, with the place inside the
function as a related label, as `compile_error` is. A mistake the function makes whatever it is
given is reported once, in the function.

## Where reflection works

Reflection works in code that can be worked out while compiling: a generic function using its
type parameter as a value (as `problems` does), a function that isn't generic (as `routes` is),
top-level code (`reflect.fields(User) >> for field { … }` at the top of a file), a
[comptime expression](../comptime/), and a trait's default body (see
[writing your own derive](../traits/#writing-your-own-derive)).

A generic function that reflects needs its types known where it is called. Calling `problems`
from another generic function, with a value of that function's own `U`, is an error:
`'problems' reads its type while compiling, so it needs a known type here, not U`.

An unrolled loop gives what any `for` gives: a round whose value is `none` adds nothing, and a
`break` or `continue` inside it makes it a real loop over its rounds, so it means what it means
in any `for`.
