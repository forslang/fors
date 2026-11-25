---
title: "Flow and pipes"
description: "Values move left to right through stages joined with >>."
---

Fors code reads in the order it runs. A value comes first, and `>>` sends it on to what happens
to it next:

```fors
"hello" >> print
```

```text title="Output"
hello
```

## The pipe

`a >> f` means `f(a)`, and `a >> f(b, c)` means `f(a, b, c)`: the value on the left becomes the
first argument. Ordinary calls work too, so these two lines do the same:

```fors
use std.strings

"a,b,c" >> strings.split(",") >> print
print(strings.split("a,b,c", ","))
```

```text title="Output"
["a", "b", "c"]
["a", "b", "c"]
```

Functions in Fors take the value they work on first, so the pipe can fill it. There are no
methods: what other languages write as `text.split(",")` is a function with the text first.

A chain can go over several lines. A line starting with `>>` continues the one above it:

```fors
use std.lists
use std.strings

"  3, 1, 2  "
  >> strings.trim
  >> strings.split(", ")
  >> lists.map(fn(text) { text >> int })
  >> lists.sort
  >> print
```

```text title="Output"
[1, 2, 3]
```

## Names go at the end

`->` gives the value a name, at the end of the flow, where the result is:

```fors
use std.strings

"  Fors  " >> strings.trim -> name
"Hello, {name}!" >> print
```

```text title="Output"
Hello, Fors!
```

A name can also be given in the middle of a flow, and the flow goes on. Both names exist
afterwards:

```fors
use std.strings

"  a,b  " >> strings.trim -> clean >> strings.split(",") -> parts
clean >> print
parts >> print
```

```text title="Output"
a,b
["a", "b"]
```

## Stages that aren't calls

Some stages are written after `>>` like a function, but are part of the language.

`for` runs its block for each item and collects the results into a list:

```fors
[1, 2, 3] >> for n { n * 10 } >> print
```

```text title="Output"
[10, 20, 30]
```

`then` names the value itself, for a step that needs it more than once:

```fors
5 >> then n { n * n + 1 } >> print
```

```text title="Output"
26
```

`match` picks what to do by the shape of the value; see
[Enums and match](/guide/enums-and-match/).

## Putting the value elsewhere

When the value shouldn't be the first argument, `_` says where it goes:

```fors
fn greet(greeting: string, name: string): string { "{greeting}, {name}!" }

"Ada" >> greet("Hi", _) >> print
```

```text title="Output"
Hi, Ada!
```

## One value, several stages

`x >> (f, g)` sends one value through several stages and gives a tuple of the results:

```fors
use std.lists

[3, 1, 4] >> (lists.sum, length) -> (total, count)
"{total} in {count} numbers" >> print
```

```text title="Output"
8 in 3 numbers
```

## Precedence

`>>` binds tighter than comparisons, so `xs >> length == 0` asks for the length, then compares.
That also means `name == "Ada" >> print` prints `"Ada"` and compares the name with what `print`
gives back. Put a comparison in parentheses before piping it:

```fors
"Ada" -> name
(name == "Ada") >> print
```

```text title="Output"
true
```
