---
title: "Errors with Result"
description: "Failures as values: Result, ? and ?>>."
---

A function that can fail returns a `Result`: `Ok(value)` when it worked, `Err(error)` when it
didn't. A failure is a value like any other, so it can't be ignored by accident: a `Result`
thrown away unread is a compile error.

```fors
fn divide(a: int, b: int): Result[int, string] {
  if b == 0 { return Err("division by zero") }
  Ok(a / b)
}

divide(10, 2) >> print
divide(1, 0) >> print
```

```text title="Output"
Ok(5)
Err("division by zero")
```

## Handling one

`match` handles both cases:

```fors
"42" >> parse_int >> match {
  Ok(n) { "got {n}" }
  Err(message) { "failed: {message}" }
} >> print
```

```text title="Output"
got 42
```

`??` gives the value, or a fallback for an `Err`, and `?>>` runs the next stage only on an `Ok`,
passing an `Err` on:

```fors
fn double(n: int): int { n * 2 }

"x" >> parse_int ?? 0 >> print
"21" >> parse_int ?>> double >> print
```

```text title="Output"
0
Ok(42)
```

## Passing an error on: ?

Inside a function returning a `Result`, `?` after a value gives the `Ok`'s value, or returns
the `Err` from the function right away. Steps that can each fail read as a straight line:

```fors
fn sum_of(a: string, b: string): Result[int, string] {
  a >> parse_int? -> x
  b >> parse_int? -> y
  Ok(x + y)
}

sum_of("2", "3") >> print
sum_of("2", "three") >> print
```

```text title="Output"
Ok(5)
Err("can't convert \"three\" to int")
```

In a function returning an optional, `?` on an optional returns `none` the same way.

Top-level code has no function to pass a failure to, so there `?` stops the program
with the `Err` (or `none`) as it is, which suits a script that can't go on without
the value:

```fors fragment
use std.sqlite

sqlite.open("app.db")? -> db
```

```text title="Output"
error: '?' found Err(SqlError(kind: CantOpen, message: "unable to open database file"))
```

`expect` does the same anywhere with a message of your own, the error after it:

```fors fragment
"x" >> parse_int >> expect("not a number") >> print
```

```text title="Output"
error: not a number: can't convert "x" to int
```

## Changing an error, or trying again

`?` passes an error on as it is, so it must already be the function's error type. `std.results`
changes it on the way: `map_error` gives the `Err` to a function, most often a case of your own
error type, and an `Ok` stays as it is. `or_else` tries something else when a result failed:

```fors
use std.results

enum ConfigError { BadPort(string), Missing }

fn port(text: string): Result[int, ConfigError] {
  text >> parse_int >> results.map_error(BadPort)? -> n
  Ok(n)
}

"80x" >> port >> print
"x" >> parse_int >> results.or_else(fn(_e) { "8080" >> parse_int }) >> print
```

```text title="Output"
Err(BadPort("can't convert \"80x\" to int"))
Ok(8080)
```

To change an `Ok`'s value instead, `?>>` runs the next stage on it alone:
`text >> parse_int ?>> double`.

## Runtime errors

Some mistakes stop the program: an integer overflow, a division by zero, a failed `expect`.
They are bugs rather than expected failures, so they aren't `Result`s. Where a program must
survive one, such as a server handling a request, `std.panics.recover` contains it.
It runs a function and gives its value, or the runtime error that stopped it as an `Err` of a
`Panic`, with the error's message and place.

Code that has to clean up when work fails, then let the failure go on, can recover, clean up and
call `panics.resume`, which fails again with the same message at the same place:

```fors
use std.panics

fn guarded(work: fn(): int): int {
  work >> panics.recover >> match {
    Ok(value) { value }
    Err(panic) {
      "cleaning up after: {panic.message}" >> print
      panic >> panics.resume
    }
  }
}

guarded(fn() { 10 / 2 }) >> print
fn() { guarded(fn() { 10 / 0 }) } >> panics.recover >> match {
  Ok(_) { "no error" >> print }
  Err(panic) { "still failed: {panic.message}" >> print }
}
```

```text title="Output"
5
cleaning up after: division by zero
still failed: division by zero
```
