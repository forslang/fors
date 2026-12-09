---
title: "Getting started"
description: "Build Fors, make a project, run it and test it."
---

Fors is young and has no release yet, so for now you build it from source.

## What you need

- The [.NET 10 SDK](https://dotnet.microsoft.com/download), which builds the compiler.
- For native executables: `clang` and a Rust toolchain (`cargo`). Without them, Fors runs your
  programs on its own virtual machine instead and tells you so, so you can start without them.

## Build the compiler

From a clone of the repository, publish the command-line tool:

```sh
dotnet publish src/Fors.Cli -c Release
```

This makes a native executable at `src/Fors.Cli/bin/Release/net10.0/linux-x64/publish/Fors.Cli`
(`win-x64` and `Fors.Cli.exe` on Windows). Link or copy it as `fors` somewhere on your `PATH`:

```sh
ln -s "$PWD/src/Fors.Cli/bin/Release/net10.0/linux-x64/publish/Fors.Cli" ~/.local/bin/fors
```

Keep the `Std` folder next to the executable: it is the standard library, and `fors` reads it from
there.

## Make a project

```sh
fors new hello
cd hello
fors run
```

```text title="Output"
Hello from hello!
```

`fors new` makes a folder with three files:

- `fors.project`, which says this folder is a project: `Project(name: "hello")`.
- `main.fors`, the file `fors run` starts from.
- `.gitignore`, which leaves out the `build/` folder that builds go into, and a `.env` file of
  local settings.

`main.fors` is one line:

```fors title="main.fors"
"Hello from hello!" >> print
```

That is the whole idea of Fors in small: a value, then `>>`, then what happens to it.

## Write some flow

Replace `main.fors` with this:

```fors title="main.fors"
use std.lists
use std.strings

"the quick brown fox jumps over the lazy dog"
  >> strings.words
  >> for word { "{word} has {word >> length} letters" }
  >> lists.take(3)
  >> for line { line >> print }
```

```text title="Output"
the has 3 letters
quick has 5 letters
brown has 5 letters
```

Read it top to bottom: the text is split into words, each word becomes a line of text, the first
three are kept, and each is printed. The [guide](../../guide/flow/) explains each piece.

## Test it

Tests live next to the code they test, in `test` blocks:

```fors title="main.fors"
fn double(n: int): int { n * 2 }

test "doubles a number" {
  21 >> double >> assert_eq(42)
}
```

```sh
fors test
```

```text title="Output"
main.fors
  ✓ doubles a number
1 test in 1 file: 1 passed, 0 failed
```

`fors test` runs the tests of every `.fors` file under the current folder; `fors run` leaves them
out.

## Next steps

- Read the [guide](../../guide/flow/), which teaches the language in order.
- Set up [editor support](../../tools/editor/) for highlighting, errors as you type, hover and completion.
