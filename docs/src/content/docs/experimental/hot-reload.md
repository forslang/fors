---
title: "Watch and hot reload"
description: "fors run --watch and --hot."
---

:::caution[Experimental]
Hot reload runs on the VM only, and the rules for what it can take while running may change.
:::

## `--watch`: rebuild and restart

```sh
fors run --watch
```

`--watch` (`-w`) builds and runs the program, then watches the project. When a `.fors` file or
`fors.project` changes, it stops the program, builds it again and starts it again. A burst of
saves counts as one change.

- Only Fors sources count. A program writing its data or a log into its folder doesn't restart
  itself, and nothing under `build`, `bin`, `obj`, `node_modules` or a hidden folder is watched.
- Files and folders the program's [comptime code](../comptime/) read while compiling count too,
  wherever they are.
- A version that doesn't compile shows its errors, and the watch waits for the next change.
- When the program ends by itself, or with a runtime error, the watch waits for the next change
  too.
- Ctrl+C stops both the watch and the program.

It builds natively, like a plain `fors run`. Between builds it keeps the modules as it checked
them, and checks again only the ones a change reaches: the file that changed, the files that use
it, and modules it asked for code (a type deriving `json.Jsonable` has `std.json` make code for
it, so everything using `std.json` is checked again too). An edit to the main file checks only
the main file.

## `--hot`: new code in a running program

```sh
fors run --hot
```

`--hot` runs the program on the VM and, when a file changes, puts the new code into the running
program without stopping it. Its values, its globals, its open connections and its tasks all
stay. A server keeps serving, and the next request runs the new handler.

What it takes while the program runs:

- a function's new body, and a lambda's (closures made before the change run the new code too)
- new functions

Anything else restarts the program, and says what made it:

```text title="Output"
watch: struct P in main.fors is new, so it restarts
```

That includes top-level code, structs, enums, traits, type aliases, an impl's shape, `use` lines
and the modules used. A version that doesn't compile shows its errors and leaves the old one
running.

The swap happens while the program waits: for I/O, a timer, a channel or a task. A loop that
never waits takes the new code when it next does. Calls already running finish on the old code.

## Not yet

- Hot reload of native executables.
- Keeping values when a struct's fields change (today that restarts).
