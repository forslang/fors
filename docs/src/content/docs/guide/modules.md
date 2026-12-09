---
title: "Modules and projects"
description: "Files as modules, use, pub, fors.project and packages."
---

## Projects

A folder with a `fors.project` file is a project:

```fors fragment
Project(name: "shop")
```

`fors run` with no file runs the project's `main.fors`, and module paths start from the
project's folder. `fors new <name>` makes a project.

## Several programs

A project can build more than its main program: a command-line tool next to a server, a
worker, or the part of a web app that runs in the browser. Name each under `programs:`, with its
file and what it is built for, `"native"` (the default) or `"wasm"`:

```fors fragment
Project(
  name: "shop",
  programs: [
    "app": Program(main: "app.fors", target: "wasm"),
    "import": Program(main: "tools/import.fors"),
  ],
)
```

`fors build` builds them all with the main program, and `fors run` builds them before it runs the
main program, so one command does everything. Each goes into a folder of its own,
`build/debug/<name>` (or `build/release/<name>`): a native program as `<name>`, a wasm one as
`<name>.wasm` with its loader `<name>.mjs`. With `--watch`, a change to any of them builds it
again.

The main program finds one with `project.built`, which gives that folder in the configuration it
was built in, so a web server serves the browser's part straight from where it was built:

```fors fragment
use std.http
use std.project

"app" >> project.built -> app

http.serve(http.Server(port: 8080), fn(request) { request >> http.file(app) ?? http.not_found() }) -> _
```

`project.configuration()` is `"debug"` or `"release"`, for anything else that should differ
between the two.

## Environment variables for development

A program reads its configuration from environment variables with `env.get`, and in production
they are set by whatever runs it. While developing, `fors run` sets them for you from two places:

- **A `.env` file** next to `fors.project`, for values that differ per machine or are secret. Keep
  it out of version control; `fors new` adds it to `.gitignore`.
- **`run_env` in `fors.project`**, for values that are fine to commit.

```fors fragment
Project(
  name: "weather",
  run_env: ["API_URL": "https://staging.example.com", "PORT": "8000"],
)
```

```sh title=".env"
# local settings
API_KEY="abc123"
PORT=9000
```

```fors fragment
use std.env

env.get("API_KEY") ?? "" -> key
env.get("PORT") ?? "8080" >> parse_int ?? 8080 -> port
```

A variable the environment already has wins (`PORT=7000 fors run` gives 7000), then the `.env`
file, then `run_env`, so the program above gets port 9000. `env_files` names other files, relative
to `fors.project` (`env_files: [".env", ".env.local"]`, a later one winning, one that isn't there
skipped), and `fors run --env-file staging.env` reads that file instead.

A `.env` file holds `NAME=value` lines, `#` comments and blank lines. A value may be in double
quotes, where `\n`, `\t`, `\"` and `\\` are escapes, or in single quotes, taken as written; a
line may start with `export `. Nothing is interpolated: `${HOME}` stays as it is written. A line
that is none of these stops `fors run` with its file and line.

Only `fors run` sets these. `fors build` makes a program that sees only its real environment, and
`fors test` doesn't read them either, so tests don't depend on a file on one computer.

## Modules

Every `.fors` file is a module, named by its path from the project's folder: `common.fors` is
`common`, and `shared/text.fors` is `shared.text`. Names are private to their file unless
marked `pub`:

```fors fragment
# common.fors
pub fn double(n: int): int { n * 2 }

pub struct Point { x: int, y: int }

fn helper(): int { 1 }   # only common.fors can use this
```

A module only declares things: functions, structs, enums, traits and values bound with `->`.
Only the file being run runs statements.

## use

`use` brings a module or its names into a file. It is written once, at the top:

```fors fragment
use common                      # common.double, common.Point
use common -> c                 # c.double
use common.double               # double
use common.{double -> twice, Point}
```

A renamed name replaces the original. There is no `use common.*`: every name a file uses comes
from somewhere you can see.

An enum brought in by itself brings its cases in bare (`use std.http.Method`, then `Get`). A
list can also name single cases, `use std.http.{Get, Post}`. A case keeps its name: it can't
be renamed with `->`.

A module can pass on names from another with `pub use`:

```fors fragment
pub use shared.text.{shout, Note}
```

`pub use` with a whole module passes the module on, as a submodule: after `pub use helpers` in
`common.fors`, a file can write `use common.helpers` or `common.helpers.double(…)`. A `->`
gives it another name there.

## The standard library

The standard library lives under `std`. The prelude (`print`, `length`, `get`, `push`, `Result`
and more) is visible everywhere; every other module is used through its full path or a `use`:

```fors
use std.strings

"  a  " >> strings.trim >> print
"  b  " >> std.strings.trim >> print
```

```text title="Output"
a
b
```

A function of your own with a built-in's name replaces the built-in in the whole file, lines
above it too. That is allowed, but it's warned of (`'get' replaces the built-in get in this
file`) unless the function is `pub`, a module's named for its callers (`http.get`).

`std` is reserved: `use strings` always means a file of your own, and `use std.strings` the
standard one. See the [standard library reference](../../reference/std/) for every module.

## Packages

A package is another project your project uses: a Git repository, or a folder on your
computer. List them in `fors.project` under the names your code uses them by:

```fors fragment
Project(
  name: "shop",
  dependencies: [
    "png": Dependency(git: "https://github.com/someone/fors-png", version: "1.2.0"),
    "util": Dependency(path: "../util"),
  ],
)
```

`fors add` writes the entry for you, taking a repository's latest version, and `fors remove`
takes one out again:

```sh
fors add https://github.com/someone/fors-png
fors add ../util
```

Packages live under the root `pkg`, as the standard library lives under `std`, so a package
can never clash with a module of your own:

```fors fragment
use pkg.png               # the package's lib.fors
use pkg.png.encode        # one name from it
use crc                   # your own crc.fors
```

`use pkg.png` loads the file named by the package's `lib:` in its own `fors.project`,
`lib.fors` unless it says otherwise. That file is the package's whole API: what it marks `pub`
can be used, and nothing else. A package can have as many modules as it likes inside, where
`use crc` means its own crc.fors and `pub` lets its files share names, but code outside sees
only the lib file. To offer a name from another of its modules, the lib file passes it on:

```fors fragment
# lib.fors of the png package
use crc
pub use crc.{crc32}
pub fn encode(width: int, height: int, rgb: bytes): bytes { … }
```

So a package can reorganise its own modules without breaking anyone using it.

A bigger package can pass on whole modules the same way, which users reach as submodules:

```fors fragment
# lib.fors of an http package
pub use client
pub use server
```

```fors fragment
use pkg.http.client            # or: use pkg.http, then http.client.get(…)
client.get("https://example.com")
```

Modules the lib file doesn't pass on stay private to the package.

`fors run`, `build` and `test` fetch whatever is missing before they compile. Git packages are
copied into `.fors/packages/` in your project, which belongs in `.gitignore` (`fors new` puts
it there); a path package is used where it is, so changes to it show at once. The exact
versions are written to `fors.lock`, with each package's commit. Commit `fors.lock` with the
project, and everyone who builds it gets the same code.

When packages ask for different versions of one package, the highest wins. A version is a
Git tag, `1.2.0` or `v1.2.0`. A path dependency in your own `fors.project` wins over
everything, so you can work on a package in place while the others still use it.
