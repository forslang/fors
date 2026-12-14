---
title: "Getting started"
description: "Install Fors, make a project, run it and test it."
---

## Install

Download the archive for your system from the
[releases](https://github.com/forslang/fors/releases): `linux-x64`, `windows-x64` or
`macos-arm64` (Apple silicon). Unpack it anywhere and put its folder on your `PATH`. Keep the
folder together: `fors` reads the standard library (`Std`) and the runtime from next to itself.

```sh
tar -xzf fors-0.1.4-linux-x64.tar.gz -C ~/.local/share
ln -s ~/.local/share/fors-0.1.4-linux-x64/fors ~/.local/bin/fors
```

The executables aren't signed yet. On macOS, an archive downloaded with a browser is
quarantined, and macOS refuses to run what is in it, so clear that first:
`xattr -dr com.apple.quarantine fors-0.1.4-macos-arm64`. On Windows, SmartScreen may ask
before the first run.

There is also an image to build programs in, with everything installed:
`ghcr.io/forslang/fors:0.1.4`.

## What else you need

Fors builds your programs into native executables with `clang`. Run `fors setup`: it checks what
is there and says how to install what isn't, and on macOS and Windows offers to start the
installers.

- Linux: the `clang` package (`sudo apt install clang`, `sudo dnf install clang`).
- macOS: Xcode's command line tools (`xcode-select --install`).
- Windows: [LLVM](https://github.com/llvm/llvm-project/releases) for `clang`, and Visual
  Studio's C++ build tools (the *Desktop development with C++* workload of the Build Tools),
  whose libraries it links with: `winget install --id LLVM.LLVM` and the Build Tools'
  installer, which `fors setup` starts for you.

## Build from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download), and for native executables
`clang` and a Rust toolchain (`cargo`), which builds the runtime. From a clone of the
repository, publish the command-line tool:

```sh
dotnet publish src/Fors.Cli -c Release
```

This makes a native executable at `src/Fors.Cli/bin/Release/net10.0/linux-x64/publish/Fors.Cli`
(`win-x64` and `Fors.Cli.exe` on Windows, `osx-arm64` on a Mac). Link or copy it as `fors`
somewhere on your `PATH`:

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
