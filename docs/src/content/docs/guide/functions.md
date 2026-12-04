---
title: "Functions and lambdas"
description: "Declaring functions, lambdas, closures and generics."
---

## Functions

A function names its parameters with their types, and its return type after `:`. Its value is
its last expression:

```fors
fn double(n: int): int { n * 2 }

21 >> double >> print
```

```text title="Output"
42
```

A function without a return type returns `none`, and is called for what it does:

```fors
fn greet(name: string) {
  "Hello, {name}!" >> print
}

"Ada" >> greet
```

```text title="Output"
Hello, Ada!
```

Functions can be declared anywhere at the top level, before or after their use.

## Leaving early

`return` leaves a function with a value, for cases handled up front:

```fors
fn describe(n: int): string {
  if n < 0 { return "negative" }
  if n == 0 { return "zero" }
  "positive"
}

[-1, 0, 5] >> for n { n >> describe } >> print
```

```text title="Output"
["negative", "zero", "positive"]
```

A call that is the last thing a function does doesn't grow the stack, so recursion in that
position can go as deep as it needs.

## Lambdas

A function without a name is a value, written the same way. Its parameter and return types can
be left out when the place it is given to says them:

```fors
use std.lists

[1, 2, 3] >> lists.map(fn(n) { n * n }) >> print
fn(a: int, b: int): int { a + b } -> add
add(2, 3) >> print
```

```text title="Output"
[1, 4, 9]
5
```

The place can be further out: the type wanted where a generic call stands reaches the lambdas
in its arguments, through lists, branches and other calls, and a lambda a lambda gives back
takes its types from the first one's return type. Here `on` is told `Step[int]` by the
function's return type, so `n` is an `int`:

```fors
enum Step[T] { Change(fn(T): T), Done }

fn on[T](change: fn(T): T): Step[T] { Change(change) }

fn steps(): [Step[int]] { [on(fn(n) { n + 1 }), on(fn(n) { n * 10 }), Done] }

steps() >> for step {
  step >> match {
    Change(change) { change(4) }
    Done { 0 }
  }
} >> print
```

```text title="Output"
[5, 40, 0]
```

A parameter can take a tuple apart as it comes in, with names, `_` and tuples of them, as
`-> (a, b)` does. In a lambda its type can be left out too; a declared function writes it after
the tuple:

```fors
use std.lists
use std.maps

["a": 3, "b": 1, "c": 2] >> maps.entries >> lists.sort_by(fn((_, count)) { -count }) >> print

fn area((width, height): (int, int)): int { width * height }

(4, 5) >> area >> print
```

```text title="Output"
[("a", 3), ("c", 2), ("b", 1)]
20
```

A lambda copies the values of the names it uses from around it when it is made:

```fors
use std.lists

fn adder(amount: int): fn(int): int { fn(n) { n + amount } }

10 >> adder -> add_ten
[1, 2] >> lists.map(add_ten) >> print
```

```text title="Output"
[11, 12]
```

Since it holds a copy, a lambda can't use a `mut` variable from around it: it would never see
the variable change. That's a compile error, with a note saying why.

## Local functions

A `fn` inside a block is local to it. It can call itself, and functions written one after
another can call each other:

```fors
fn count_down(from: int): [int] {
  fn step(n: int, so_far: [int]): [int] {
    if n == 0 { so_far } else { step(n - 1, so_far >> push(n)) }
  }

  step(from, [])
}

3 >> count_down >> print
```

```text title="Output"
[3, 2, 1]
```

## Generic functions

Type parameters go in brackets after the name, and are worked out from the arguments at each
call:

```fors
fn pair[T](value: T): (T, T) { (value, value) }

1 >> pair >> print
"a" >> pair >> print
```

```text title="Output"
(1, 1)
("a", "a")
```
