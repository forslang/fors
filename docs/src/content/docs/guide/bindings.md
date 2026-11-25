---
title: "Values and bindings"
description: "Immutable bindings, mut variables and value semantics."
---

## Binding a name

`value -> name` gives a value a name. It is immutable: it always means that value.

```fors
42 -> answer
answer + 1 >> print
```

```text title="Output"
43
```

Binding the same name again makes a new name that hides the old one, from there on:

```fors
1 -> x
x + 1 -> x
x >> print
```

```text title="Output"
2
```

## Variables that change

`-> mut` makes a variable, and `=>` gives it a new value. The new value is written first and
the name last, as everywhere in Fors:

```fors
0 -> mut total
total + 5 => total
total * 2 => total
total >> print
```

```text title="Output"
10
```

Using `=>` on a name that isn't `mut` is a compile error, which says how to fix it:

```fors fragment
1 -> count
count + 1 => count   # error: 'count' is not mutable
```

## Values, not references

Lists, maps, sets and structs are values. Changing one never changes another, even after a copy.
Functions like `push` give back a new list and leave the one given to them as it was:

```fors
[1, 2] -> mut numbers
numbers -> before
numbers >> push(3) => numbers

numbers >> print
before >> print
```

```text title="Output"
[1, 2, 3]
[1, 2]
```

So changing a list always goes through `=>`, and nothing changes behind your back. Under the
hood a list that nothing else holds is changed in place, so building one with `push` is fast.

## Taking tuples apart

A tuple can be bound to several names at once, and `=>` can assign several at once, which
makes a swap one line:

```fors
(1, 2) -> mut (a, b)
(b, a) => (a, b)
"{a} {b}" >> print
```

```text title="Output"
2 1
```

## Unused names

A name that is bound and never read is a warning. A name starting with `_` says that's on
purpose:

```fors
(1, 2) -> (first, _second)
first >> print
```

```text title="Output"
1
```
