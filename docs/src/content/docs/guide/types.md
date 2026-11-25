---
title: "Types"
description: "The built-in types, type annotations and inference."
---

Fors is statically typed: every value has a type the compiler knows, and most of the time it
works them out by itself.

## Built-in types

| Type | Values |
| --- | --- |
| `int` | whole numbers, 64 bits; overflowing is an error, not a wrap-around |
| `float` | 64-bit floating point numbers: `1.5`, `2e9` |
| `string` | text: `"hello"` |
| `bool` | `true` and `false` |
| `none` | the value `none`, meaning nothing |
| `range` | a range of ints: `1..5`, `1..=5` |
| `bytes` | raw bytes |

Collections and other types are built from these:

| Type | Written | Example |
| --- | --- | --- |
| list | `[int]` | `[1, 2, 3]` |
| map | `[string: int]` | `["a": 1]` |
| set | `Set[int]` | `Set([1, 2])` |
| tuple | `(int, string)` | `(1, "a")` |
| function | `fn(int): int` | `fn(n: int): int { n * 2 }` |
| optional | `int?` | an `int`, or `none` |

## Ints and floats don't mix

`1 + 1.5` is a compile error: an int and a float are different types. Convert one to the other
with `float(…)` or `int(…)` (which truncates toward zero):

```fors
3 -> count
count >> float -> as_float
as_float / 2.0 >> print
2.7 >> int >> print
```

```text title="Output"
1.5
2
```

Text converts the same way, with the type's name as a function: `"42" >> int` and
`42 >> string`.

## Writing a type

A bind can say its type after the name. That's needed when a value doesn't say enough by
itself, such as an empty list:

```fors
[] -> mut names: [string]
names >> push("Ada") => names
names >> print
```

```text title="Output"
["Ada"]
```

Often the compiler can tell from later code: if `names >> push("Ada")` follows, `[] -> mut names`
is a list of strings without saying so.

## Type aliases

`type` gives a type a shorter name. It is the same type, just named:

```fors
type Grid = [(int, int): string]

fn empty(): Grid { [:] }

empty() >> set((0, 0), "#") >> print
```

```text title="Output"
[(0, 0): "#"]
```
