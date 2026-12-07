---
title: "Control flow"
description: "if, else chains, for, while, break and continue."
---

## if is an expression

`if` gives a value, so it can be bound or piped like any other:

```fors
7 -> n
if n % 2 == 0 { "even" } else { "odd" } -> kind
kind >> print
```

```text title="Output"
odd
```

A chain of conditions is written `else condition {`, without another `if`:

```fors
fn size(n: int): string {
  if n < 10 { "small" } else n < 100 { "medium" } else { "large" }
}

[5, 50, 500] >> for n { n >> size } >> print
```

```text title="Output"
["small", "medium", "large"]
```

An `if` without an `else` gives `none` when its condition is false, so its value is
[optional](../optionals/).

## for collects a list

`for` comes after the collection it goes through, and gives a list of its block's values.
`continue` leaves an item out, so `for` both maps and filters:

```fors
1..=10 >> for n {
  if n % 3 != 0 { continue }
  n * n
} >> print
```

```text title="Output"
[9, 36, 81]
```

`break` stops the loop with what it collected so far, and `break x` adds `x` as the last item
first, which finds the first match:

```fors
[4, 8, 15, 16] >> for n {
  if n % 2 == 1 { break n }
} >> print
```

```text title="Output"
[15]
```

Even then a `for` gives a list, `[15]` rather than `15`. To find one value, `std.lists.find` gives it
as an optional, none when nothing matches:

```fors
use std.lists
[4, 8, 15, 16] >> lists.find(fn(n) { n % 2 == 1 }) >> print
```

```text title="Output"
15
```

A loop used only for what it does needs nothing special; its list is just not used:

```fors
["a", "b"] >> for letter { letter >> print }
```

```text title="Output"
a
b
```

## Ranges

`a..b` is the ints from `a` up to, but not including, `b`, and `a..=b` includes `b`. A range is a
value of its own: nothing is listed until it is used.

```fors
(1..4) >> print
1..=3 >> for n { n * 2 } >> print
```

```text title="Output"
1..4
[2, 4, 6]
```

A range given where a function wants a list of ints is the list of its ints, so the list functions
work on ranges too:

```fors
use std.lists
0..6 >> lists.find(fn(k) { k * k > 10 }) >> print
1..=10 >> lists.count(fn(n) { n % 3 == 0 }) >> print
1..=100 >> lists.sum >> print
```

```text title="Output"
4
3
5050
```

Built-ins with a shape for ranges, such as `get`, `length` and `has`, keep them ranges.

## while

`while` repeats its block as long as its condition holds. It is a statement and has no value:

```fors
1 -> mut n
while n < 100 {
  n * 3 => n
}

n >> print
```

```text title="Output"
243
```

`break` and `continue` work in `while` too.
