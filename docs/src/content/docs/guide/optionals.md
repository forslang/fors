---
title: "Optionals"
description: "Values that may be none, and the tools for them."
---

An optional type, written `T?`, holds either a `T` or `none`. Many standard functions give one
where something may be missing, such as `get` on a list or a map:

```fors
[10, 20] -> numbers
numbers >> get(0) >> print
numbers >> get(5) >> print
```

```text title="Output"
10
none
```

An `int?` can't be used as an `int`: the compiler makes you decide what `none` means.

## A fallback: ??

`??` gives the value, or the fallback when it is `none`:

```fors
["a": 1] -> counts
counts >> get("a") ?? 0 >> print
counts >> get("z") ?? 0 >> print
```

```text title="Output"
1
0
```

The fallback can also leave: `?? continue`, `?? break` or `?? return`:

```fors
["1", "x", "3"] >> for text {
  text >> parse_int ?? continue
} >> print
```

```text title="Output"
[1, 3]
```

## Going on only with a value: ?>>

`?>>` runs the next stage only when there is a value; `none` passes through:

```fors
fn double(n: int): int { n * 2 }

[5] >> get(0) ?>> double >> print
[5] >> get(9) ?>> double >> print
```

```text title="Output"
10
none
```

## Checking for none

After a check, the compiler knows the value is there, so it can be used directly:

```fors
fn shout(name: string?): string {
  if name == none { return "nobody" }
  name ++ "!"
}

"Ada" >> shout >> print
none >> shout >> print
```

```text title="Output"
Ada!
nobody
```

An `if` can also bind the value when there is one:

```fors
fn first_word(words: [string]): string {
  if words >> get(0) -> word { "starts with {word}" } else { "no words" }
}

["hi", "there"] >> first_word >> print
[] >> first_word >> print
```

```text title="Output"
starts with hi
no words
```

A tuple can be taken apart as it is bound, as with `-> (a, b)`:

```fors
fn describe(scores: [string: (int, int)], name: string): string {
  if scores >> get(name) -> (won, lost) { "{name}: {won} won, {lost} lost" } else { "{name}: no games" }
}

["ada": (3, 1)] -> scores
scores >> describe("ada") >> print
scores >> describe("bo") >> print
```

```text title="Output"
ada: 3 won, 1 lost
bo: no games
```

## When it must be there

`expect` gives the value, or stops the program with your message. Use it where `none` would be
a bug, so the error says what went wrong:

```fors
["config"] >> get(0) >> expect("the list is never empty") >> print
```

```text title="Output"
config
```
