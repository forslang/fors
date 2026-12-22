---
title: "The fors command"
description: "new, run, build, test, fmt, doc, setup, self update and the package commands."
---

`fors` is the whole toolchain: one command for making projects, running, building, testing and
formatting. `fors --help` and `fors <command> --help` list every option.

## fors new

```sh
fors new hello        # a new folder named hello
fors new .            # the current folder, named after it
fors new hello -o apps/hello
```

Makes a project: `fors.project`, a `main.fors` that prints a greeting, and a `.gitignore` for the
`build/` folder, fetched packages and the `.env` file. In a folder that already holds files, it only adds the ones missing and never
overwrites anything. A folder that is a project already is refused.

### From a template

```sh
fors new my_app --template https://github.com/someone/fors-web
fors new my_app --template https://github.com/someone/fors-web#api
fors new my_app -t ../fors-web
```

A package can ship templates: each folder under its `templates/` is one, a working project of
its own, usually using the package by a path back to it (`Dependency(path: "../..")`), so the
package can build and test it. `--template` copies one into a new, empty folder, gives it the
project's name, and points that dependency at where the package came from: the repository at its
latest version tag, or the folder. With several templates, `#name` picks one (`app` if there is
one and none is picked). What building and fetching leave (`build/`, `fors.lock`, hidden folders)
isn't copied.

## fors run

```sh
fors run              # the project's main file
fors run day1.fors    # a file
fors run day1.fors input.txt
fors run -- --verbose # arguments for the main file, after --
```

Builds the program as a native executable and runs it. Without a file, it runs the project's main
file (`main.fors`, or `main:` in `fors.project`), found from the current folder or above. The
program's arguments come after its file, or after `--` (always when one starts with `-`). The
project's other [programs](../../guide/modules/#several-programs) are built first, when it runs
the main file.

The program starts with environment variables from the project's `.env` file and `run_env` in
`fors.project` already set, under any it already has; see
[environment variables for development](../../guide/modules/#environment-variables-for-development).
With `--watch`, editing the `.env` file runs it again.

Building needs `clang`; without it, `fors run` fails and says so, and
[`fors setup`](#fors-setup) says how to install it.

| Option | What it does |
| --- | --- |
| `-c debug` / `-c release` | how to build: debug (the default, quick to build, with debug information) or release (optimized) |
| `--rebuild` | compile everything again, using nothing earlier builds kept (see [`fors build`](#fors-build)) |
| `--no-build` | run the executable the last build left, as it is, without building (it fails if there's none) |
| `-w`, `--watch` | run again whenever a source file changes; see [watch and hot reload](../../experimental/hot-reload/) |
| `--hot` | take changed functions while the program runs |
| `--env-file <path>` | read environment variables from this file instead of the project's `.env` files |
| `--trace` | print every pipe stage's value as it runs, to stderr |
| `--error-format short` | one line per error instead of a frame |
| `--tokens`, `--ast`, `--bytecode` | print the compiler's view instead of running |

### `--trace`

`--trace` shows the flow: each stage of every pipe, with its place and the value it gave. The
program is built as `fors run` builds it, with every stage of your code traced (not the standard
library's), into an executable of its own next to the usual one; a value longer than 80 characters
is cut.

```fors fragment
use std.strings

"a,b,c" >> strings.split(",") >> length -> n
n >> print
```

```text title="Output (stderr)"
3:1   "a,b,c"
3:12  >> strings.split(",")  ["a", "b", "c"]
3:34  >> length              3
4:1   n                      3
4:6   >> print               none
```

## fors build

```sh
fors build
fors build -c release
fors build tools/gen.fors -o gen
```

Builds a native executable without running it. Inside a project, executables go into its `build/`
folder: `build/debug/<name>` or `build/release/<name>` for the main file, and other files at
their path inside the project. Outside a project, the executable goes next to the source, and
`-o` puts it exactly where you say. The project's other
[programs](../../guide/modules/#several-programs) are built with its main file, each into
`build/debug/<name>/`.

It says what it's doing as it goes, which matters most in a CI or container log, where the seconds a release
build spends in clang would otherwise look like a hang:

```text
compiling main.fors (release)
linking with clang (compiled in 2.93s, 8.6 MB of IR, optimizing)
build succeeded in 11.43s: main.fors → build/release/weatherapi-fors
```

A build that would make the same executable makes nothing: none of the program's files, the
`.fors` files beside them, `fors.project` and `fors.lock`, or what [comptime](../../experimental/comptime/)
code read has changed since the last build. It is done in a moment, and says only `build succeeded`.
A program whose comptime code reads the clock, or that has warnings (so they show each time), is
always compiled again. The `linking` line is also left out when the program compiled to the same
code as before.

`--rebuild` compiles everything again, using nothing earlier builds kept, comptime results from
the cache included (`fors run` and `fors test` take it too).

A debug build of a large program is compiled in parts of about 512 KB of IR, side by side (the
`linking` line says `in 46 parts`). `build/debug/<name>.parts/` keeps each part's IR and compiled
code, and the next build compiles only the parts that changed (`2 of 46 parts changed`). A change
to a function's body changes its own part; a new function, type or generic copy changes a few
more. Adding or removing a top-level variable changes them all, since each part lists the
program's variables for the debugger. A release build is compiled as a whole, so clang can
optimize across all of it.

The runtime is compiled in, so the executable runs on its own, with nothing to install where it
runs. Run through `fors run`, its runtime errors are shown in the same frames as the VM's; run on
its own, it prints them one to a line, `file:line:column: error: …`.

A debug build has debug information (DWARF, on Windows too), so a native debugger such as lldb or
gdb can stop at a line of your code, step through it, and show the call stack and each function's
local and top-level variables. (Visual Studio's debugger doesn't read DWARF: on Windows, use lldb,
which comes with LLVM.)

```sh
fors build
gdb build/debug/app
(gdb) break main.fors:12
(gdb) run
```

A variable declared in a loop or a block shows only while stopped inside it. An `int`, a `float`
or a `bool` shows as itself. In lldb, anything else (text, lists, structs) shows as Fors prints it,
with its fields or items to expand, once the script for Fors values is loaded. It is next to `fors`,
in `runtime/lldb/fors_lldb.py`, and the VS Code extension loads it by itself:

```sh
(lldb) command script import /path/to/fors/runtime/lldb/fors_lldb.py
```

The standard library's functions show in the call stack as `std.<module>.<name>`, with their lines.
The script makes lldb's step into go through them, to the program's code they call. A copy of a
generic function has the function's name, so a breakpoint on it stops in each.

### WebAssembly

```sh
fors build --target wasm -c release
fors run --target wasm            # builds, then runs it through Node
```

`--target wasm` builds a WebAssembly module instead, `<name>.wasm`, with a small loader next to
it, `<name>.mjs`, which runs it in a browser or in Node: `node <name>.mjs`, or from a page:

```js
import { start } from "./demo.mjs";
await start();                                 // what it prints goes to the console
await start({ write: (stream, text) => … });   // or wherever you like (stream 2 is errors)
```

A program talks to the page through [`std.js`](../../reference/std/js/): `js.call(name, text)` calls a
JavaScript function the page passed in (`start({ functions: { name: (text) => … } })`), and
`js.serve(initial, handle)` keeps the program answering after its own code has run: each
`program.send(text)` from the page runs `handle` with the state, which carries on to the next.
Text is what crosses, so anything else goes as JSON.

A program behaves exactly as it does natively, with two differences. WebAssembly has no
operating system, so tasks and channels and sockets (`std.net`, `std.http`) are refused when the
program reaches them (a module that only could use them, such as a library's server helpers, is
fine), while files, the environment, arguments and reading the console just aren't there. And
the JavaScript engine's call stack is small (about a megabyte), so recursion thousands of levels
deep ends in a stack overflow. It needs Rust's `wasm32-unknown-unknown` target to build from the
repository (`rustup target add wasm32-unknown-unknown`).

## fors test

```sh
fors test                     # every file under the current folder
fors test day1.fors
fors test -f "part 1"         # tests whose names hold the text
fors test -f "part 1" --exact
```

Runs the `test` blocks of the files given, or of every `.fors` file in the folders given. Files
without tests aren't compiled. Each test runs on its own, so one failing doesn't stop the others.
A failed `assert_eq` shows both values with a `^` under the first difference. The tests are
built natively, as `fors run` builds a program. See [testing](../../guide/testing/).

## fors setup

```sh
fors setup
```

Checks what building programs needs on this computer and says how to install what is missing:

```text
✗ clang isn't installed
✓ the runtime
- wasm-ld isn't installed (only --target wasm needs it)

To build programs, install what is missing:
  sudo dnf install clang lld
```

| System | What it needs | How `fors setup` installs it |
| --- | --- | --- |
| Linux | `clang`, and `lld` (which links faster, and links WebAssembly) | prints the command for your distribution's package manager |
| macOS | Xcode's command line tools | offers to run `xcode-select --install` |
| Windows | LLVM, and Visual Studio's C++ build tools (the libraries clang links with) | offers to install both with `winget` |

On Windows, `fors` also finds clang in LLVM's usual folder (`C:\Program Files\LLVM\bin`) when it
isn't on the `PATH`. `--yes` starts the installers without asking.

## fors self update

```sh
fors self update            # the latest version
fors self update 0.1.7      # that version, also an older one
fors self update --check    # only says whether there is a newer one
```

Installs another release of `fors` in place of the one running. It downloads the release's
archive for your system from GitHub, checks it against the release's `SHA256SUMS`, unpacks it
next to the folder `fors` runs from (`fors-0.1.8-linux-x64` beside `fors-0.1.7-linux-x64`),
checks that it runs, and switches to it:

- the links on your `PATH` that lead into the old folder (`~/.local/bin/fors`, and
  `fors-language-server` when you linked it too) are pointed into the new one;
- a line of your shell's profile that puts the old folder on the `PATH` (as the macOS install
  steps do, in `~/.zprofile`) is changed to name the new one;
- on Windows, the old folder in your user `Path` is replaced by the new one, and the other entries
  stay as they are.

A changed profile or `Path` applies to terminals opened afterwards. The version replaced is kept,
so `fors self update 0.1.7` goes back to it without downloading; older ones are removed.

It only updates a `fors` installed from a release archive. A build from the repository updates
with `git pull` and `dotnet publish`, and the [container image](../deploying/) by pulling a newer
one. (`fors update` is the project's packages'.)

## fors fmt

```sh
fors fmt              # every file under the current folder
fors fmt main.fors
fors fmt --check      # list what isn't formatted, and fail if anything is
```

Formats Fors files in place. Indentation is two spaces per open bracket, spacing follows one set
of rules, trailing comments on neighbouring lines line up, and `use` lines are sorted. Every
line break you wrote is kept, so the shape of your code stays yours. A file with parse errors is
left alone.

## fors doc

```sh
fors doc docs/src/content/docs/reference/std
```

Writes the [standard library reference](../../reference/std/) as Markdown pages, from the
standard library's own doc comments. It is how this site's reference is made.

## fors add

```sh
fors add https://github.com/someone/fors-png      # its latest version
fors add https://github.com/someone/fors-png --version 1.0.0
fors add ../util                                  # a folder, used as it is
fors add ../util --name tools                     # used as pkg.tools
```

Adds a package to `fors.project` and fetches it. It is named after the package's own project
name (`-` becomes `_`) unless `--name` says otherwise.

## fors remove

```sh
fors remove png
```

Takes packages out of `fors.project` (and `dependencies` with them when none are left), then
removes them from `.fors/packages` and `fors.lock`.

## fors fetch

```sh
fors fetch
```

Fetches the project's packages exactly as `fors.lock` says, and chooses and locks any that are
new. After deleting `.fors/`, it brings back the same packages. `fors run`, `build` and `test`
do this by themselves when something is missing.

## fors update

```sh
fors update           # every Git package
fors update png       # just png
```

Moves the project's Git dependencies to their repositories' latest versions in `fors.project`,
then fetches them.

## Exit codes

`0` when everything worked, `1` for errors in the program (or a failed test), `2` for a mistake
on the command line. `fors run` exits with the program's own code, as given to `exit`.
