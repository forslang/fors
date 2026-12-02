---
title: "Lists, maps, sets and tuples"
description: "The collections and the functions that work on them."
---

Every collection is a value: changing one gives a new one and leaves the old one as it was
(see [Values and bindings](../bindings/)). The basic operations are always available;
helpers on a topic live in modules such as `std.lists`.

## Lists

```fors
[10, 20, 30] -> numbers

numbers >> length >> print
numbers >> get(1) >> print
numbers >> get(9) >> print
numbers >> push(40) >> print
numbers ++ [0] >> print
```

```text title="Output"
3
20
none
[10, 20, 30, 40]
[10, 20, 30, 0]
```

`get` gives an optional: `none` when the index is outside the list, so a missing item is
handled where it is read instead of stopping the program. `get_or` gives a fallback instead.

`std.lists` has the usual helpers:

```fors
use std.lists

[3, 1, 4, 1, 5] -> numbers

numbers >> lists.sort >> print
numbers >> lists.sum >> print
numbers >> lists.filter(fn(n) { n > 1 }) >> print
numbers >> lists.unique >> print
numbers >> lists.enumerate >> lists.take(2) >> print
```

```text title="Output"
[1, 1, 3, 4, 5]
14
[3, 4, 5]
[3, 1, 4, 5]
[(0, 3), (1, 1)]
```

## Maps

A map is written with `:` between keys and values; `[:]` is an empty one. Keys come out in
order, so a map prints and loops the same way every time:

```fors
use std.maps

["b": 2, "a": 1] -> ages

ages >> print
ages >> get("a") >> print
ages >> get_or("z", 0) >> print
ages >> set("c", 3) >> print
ages >> maps.entries >> for (name, age) { "{name}: {age}" } >> print
```

```text title="Output"
["a": 1, "b": 2]
1
0
["a": 1, "b": 2, "c": 3]
["a: 1", "b: 2"]
```

Counting with a map is a fallback and a `set`:

```fors
[:] -> mut counts: [string: int]
["a", "b", "a"] >> for word {
  counts >> set(word, (counts >> get_or(word, 0)) + 1) => counts
}

counts >> print
```

```text title="Output"
["a": 2, "b": 1]
```

`maps.update` does the same in one step: `counts >> maps.update(word, 0, fn(n) { n + 1 })`.

A list, a text or a map kept in a map is changed by taking it out with `maps.pop`, changing it
and setting it back. `pop` gives the value (none when the key is missing) and the map without it,
so while the value changes, nothing else holds it, and a native build changes it in place instead
of copying it. `maps.update` works this way too:

```fors
use std.maps

["jobs": ["a"]] -> mut queues
queues >> maps.pop("jobs") -> (jobs, rest)
rest >> set("jobs", (jobs ?? []) ++ ["b"]) => queues

queues >> print
```

```text title="Output"
["jobs": ["a", "b"]]
```

## Sets

```fors
use std.sets

Set([3, 1, 3]) -> seen

seen >> print
seen >> has(1) >> print
seen >> push(2) >> print
seen >> sets.union(Set([9])) >> print
```

```text title="Output"
Set([1, 3])
true
Set([1, 2, 3])
Set([1, 3, 9])
```

## Tuples

A tuple holds a few values of different types. Read an item with `.0`, `.1`, or take it apart
with `->`:

```fors
("Ada", 36) -> person

person.0 >> print
person -> (name, age)
"{name} is {age}" >> print
```

```text title="Output"
Ada
Ada is 36
```

## Sequences

A sequence (`std.seqs`) is read one item at a time, only as far as it is needed, so it can
even be endless. `1..` counts up for ever:

```fors
use std.seqs

1.. >> seqs.map(fn(n) { n * n }) >> seqs.take(4) >> seqs.to_list >> print
```

```text title="Output"
[1, 4, 9, 16]
```
