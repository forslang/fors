---
title: "Code run while compiling"
description: "comptime expressions and what they may do."
---

:::caution[Experimental]
`comptime` works on both backends, but which values it can give back is still limited.
:::

`comptime` before an expression runs it while the program is being compiled, and the program
gets its value as a constant. It runs ordinary Fors: the same functions, the same standard
library. There is no second language for compile-time code.

## Computing ahead

```fors
fn fib(n: int): int {
  if n < 2 { n } else { fib(n - 1) + fib(n - 2) }
}

comptime fib(30) -> answer
answer >> print
```

```text title="Output"
832040
```

The program never calls `fib(30)`: the compiler worked it out, and `answer` is `832040` as if it
had been written there.

`comptime` takes the whole expression after it, so a block works for anything longer. Use
parentheses for a smaller part:

```fors
fn fib(n: int): int {
  if n < 2 { n } else { fib(n - 1) + fib(n - 2) }
}

comptime {
  1..=10 >> for n { n * n }
} -> squares
squares >> print

(comptime fib(10)) * 2 >> print
```

```text title="Output"
[1, 4, 9, 16, 25, 36, 49, 64, 81, 100]
110
```

## Reading files

Compile-time code may read files and the environment, so data can be built into the program:

```fors fragment
use std.io.files
use std.strings

comptime files.read("words.txt") ?? "" -> text
text >> strings.lines >> print
```

The file is read once, when compiling, and the built program doesn't need it to be there when it
runs. `fors run --watch` builds the program again when a file its comptime code read changes.

## What it may use

A comptime expression may use functions, types, literals and earlier comptime values. It can't
use what only exists when the program runs, such as a top-level value bound without `comptime`
or a function's local. That is `'limit' isn't known while compiling`. A function it calls that
reads such a value is an error too, which names the value it reads.

It may compute and read. Anything else is refused: writing files, the network, tasks, waiting,
reading the console, and `exit`. The error is
`only computing and reading can happen while compiling, not this (…)`, at the call that tried it.

A runtime error in a comptime expression is a compile error at its place. Anything it prints is a
warning, `printed while compiling`, with the printed lines as notes, so a `print` left in for
debugging is seen without ending up in the program's output.

## What it can give back

The value can be anything made of numbers, text, bools, `none`, ranges, lists, sets, maps,
tuples, structs, enum values and bytes. It can also be a function, a lambda, or a closure with
what it captured. It can't hold a task's handles.

## Files next to the source

`project.here` gives a path from the folder of the file the call is written in, so a module or
a package finds the files that sit beside it, wherever it is used from. With `comptime`, such a
file becomes part of the program, as Go's `embed` and Rust's `include_str!` do:

```fors fragment
use std.io.files
use std.project

# the stylesheet beside this file, read while compiling
pub fn stylesheet(): string {
  comptime ("page.css" >> project.here >> files.read ?? none >> expect("page.css is missing"))
}
```

`files.read_bytes` embeds a file that isn't text the same way.

## The cache

The results are kept in Fors's cache folder, keyed by the program's sources, the standard
library and the Fors build. A program compiled again with nothing changed reuses them without
running anything. The cache also records what each run read (each file's contents, environment
variables), and a result is reused only while those read the same. A run that read the clock is
never reused. `--rebuild` (on `fors build`, `run` and `test`) runs it again anyway, and keeps what it
gives for next time.
