---
title: "Editor support"
description: "The language server and the VS Code extension."
---

Fors comes with a language server, which gives any editor that speaks the Language Server
Protocol errors as you type, hover, completion and the rest. A VS Code extension runs it, and adds
highlighting, tasks and a debugger.

## The language server

Publish it like the command-line tool, and link it onto your `PATH`:

```sh
dotnet publish src/Fors.LanguageServer -c Release
ln -s "$PWD/src/Fors.LanguageServer/bin/Release/net10.0/linux-x64/publish/Fors.LanguageServer" \
  ~/.local/bin/fors-language-server
```

What it does:

- **Errors and warnings** as you type, in the same words as `fors run`. Unused names are faded.
- **Quick fixes**, among them:
  - a typo changed to the close name it likely meant (names, fields, types, traits, a module's
    members);
  - a missing `use` added, an unused one removed; a type or trait of a module the file doesn't
    use yet (`Request`, `Jsonable`) written through it with the `use` added;
  - a private name of your own module made `pub` there;
  - what a struct, a case or an impl is missing added, with `todo` bodies, and the arms a
    `match` is missing (or one `_` arm for the rest);
  - a trait a type parameter lacks required (`[T: Show]`), or derived or implemented for a type
    of your own;
  - a value converted to the type wanted (`string(…)`, `float(…)`, `int(…)`), or an optional
    given a fallback (`?? 0`) or `expect`;
  - a variable made `mut`, an unused name renamed to `_name`.
- **Hover**: a name's type and documentation. At a generic call, it shows the types the call
  uses.
- **Completion**, by context: names, a module's members after `.`, types where a type goes,
  traits after `[T:`, a struct's fields when making one (`Point(` offers `x:` and `y:`, and a
  case's named values likewise), the modules a `use` line can name, and inside a `match` the
  patterns its arms don't cover yet.
- **Auto-import**: names from modules the file doesn't use yet are offered too, with their
  module beside them. Accepting `trim` writes `strings.trim` and adds `use std.strings`; when the
  file already has a `use std.strings.{…}` list, the name goes into it instead. Where a type or
  trait goes, only types or traits are offered (`req: Req` offers `http.Request`). Your
  project's own modules and its packages count as well.
- **Completion after a pipe** offers only what takes the piped value first, from every module,
  so `"text" >> ` lists `strings.trim`, `strings.split`, `length` and the rest, much as other
  languages list a value's methods. What is made for the value's type comes before functions
  such as `print` that take anything.
- **Signature help** while typing a call's arguments.
- **Go to definition**, into the standard library too, plus find references, rename, and go to
  implementation for traits.
- **Inlay hints**: the type at the end of each line of a pipe written over several lines, and
  after a name bound without one.
- **Semantic highlighting** of what each name really is.
- **Outline** of the file, and workspace symbol search.
- **Formatting**, as `fors fmt` does.
- **Run test** code lenses above each `test` block.

## VS Code

The extension is in `editors/vscode` in the repository. It isn't published yet, so build it and
install it from the folder:

```sh
cd editors/vscode
npm install
npm run build
```

Then, in VS Code, run **Developer: Install Extension from Location…** and pick that folder.

### Settings

| Setting | What it is |
| --- | --- |
| `fors.server.path` | the language server to run: an executable, a command on the `PATH` (`fors-language-server`), or a `.dll` run through `dotnet` |
| `fors.cli.path` | the `fors` command for running, building and testing (`fors` if it is on the `PATH`) |
| `fors.trace.server` | log the messages between VS Code and the server: `off`, `messages` or `verbose` |
| `fors.debugger.engine` | how F5 debugs: `native` (the default, with lldb-dap) or `vm` |
| `fors.debugger.lldbDap` | the path to `lldb-dap`, when it isn't on the `PATH` or where LLVM or Xcode installs it |

### Running, building and testing

- The **run button** in the editor's title runs the open file. On `fors.project`, it runs the
  project.
- **Fors: Run Project**, **Fors: Build Project** and **Fors: Test File** are in the command palette.
  The build task is the default build, so Ctrl+Shift+B works.
- A `tasks.json` entry of type `fors` can run, build or test any file, debug or release.

Errors from tasks land in the Problems panel.

### The debugger

Press **F5** on a Fors file to debug it, with no setup. A `launch.json` configuration without a
`program` debugs the project's main file; `args`, `cwd`, `env` and `stopOnEntry` can be set too. The
program gets the environment variables `fors run` gives it: `fors.project`'s `run_env` and
`env_files` (or `.env`).

F5 builds the program in debug, as `fors build` does, and debugs the executable with `lldb-dap`,
the debug adapter that comes with LLVM's debugger lldb. Install lldb to use it: on Fedora `sudo dnf
install lldb`, on Debian and Ubuntu `sudo apt install lldb`; on macOS it comes with Xcode's command
line tools, and on Windows with LLVM, which has `clang` too. Build errors land in the Problems panel
and the program's output in the Debug Console. The debugger supports:

- breakpoints, and step over, into and out; a step stays in the program's code, going through the
  standard library's functions (into a lambda one of them calls, say)
- the call stack, of the program's functions and the standard library's (as `std.lists.map`), with
  their lines; in a recursion whose calls are each function's last thing (`is_odd` calling
  `is_even` calling `is_odd`), each call takes the place of the one before, so it runs as deep as
  it needs in one frame
- locals and globals, each seen only in the block it is declared in, with its Fors type and as Fors
  prints it (`Health(status: "ok")`, `[1, 2, 3]`), in the Variables panel and on hover
- a struct's fields, a list's or a set's items, a map's values (named by their keys), a tuple's
  elements and an enum case's values, expanded
- breakpoints with conditions, hit counts and log messages, in Fors (below)
- watches, hovers and the debug console in Fors: `health.points >> length`, `counts >> get("a") ??
  0`, `pair.0`, and calls of the program's functions (`items >> total`)

A long value is cut short, and a list, a set or a map shows its first 1000 items. A variable whose value was passed on to a call at its last use, which may
change it in place, shows as `(empty)` after it.

#### Expressions

Watches, hovers and the debug console take Fors expressions, evaluated in the frame selected in the
call stack and shown as Fors shows them (text in quotes). A variable or a field by name
(`health.points`) has its parts to expand, as in the Variables panel. In the debug console, input
that starts with one of lldb's commands (`bt`, `frame variable`) rather than a variable's name runs
as the command; a backtick before it (`` `p x ``) always does.

An expression reads what the program holds: variables and their fields (`pair.0` for a tuple's),
literals, `!`, the arithmetic and comparison operators, `++`, `&&` and `||` (which read their right
side only when it decides, as in Fors), `??`, an enum's cases without values, and the stages
`>> length` and `>> get(index or key)`. Ints, floats, bools and text compare as themselves; a
struct, a list or an enum compares by how Fors prints it.

It can call the program's functions and the standard library's, written as in the program: `f(x)`,
`x >> f(y)`, `xs >> std.lists.sum` or `xs >> lists.sum`. The call runs the program's own code, in
the paused program:

- Only functions the program calls are built into it, and a generic one only for the types it is
  called with: `nope(1)` and `twice(1.5)` say so. The functions the compiler writes in place, such
  as `contains` and `string`, can't be called; `length` and `get` work as above.
- What the call does, it does: it prints, writes files and changes what it is given in place as it
  would.
- The program's breakpoints don't stop a call. A call that fails, would end the program (`exit`) or
  runs longer than 3 seconds is undone, and says why (`the call stopped: division by zero`); the
  program is left as it was paused.

#### Conditions and log messages

A breakpoint's condition is a Fors expression, evaluated each time the breakpoint is reached; the
program stops only when it is true:

```text
health.status == "ok" && health.points >> length > 2
counts >> get("retries") ?? 0 >= 3
shape == Dot || maybe == none
```

It is an expression as above. A condition that can't be evaluated (a name that isn't there, `1 ==
"1"`) stops the program at the breakpoint, and the Debug Console says why.

A hit count stops from that hit on (`3`), or with `==`, `>=`, `>`, `<=` or `<` before the number,
or every so many hits (`% 10`). With a condition, only the hits where it holds count.

A log message (a logpoint) prints instead of stopping, with each `{expression}` in it filled in as
Fors shows it: `x is {x}, total {total}`. `{{` and `}}` print braces.

#### The VM's debugger

With `fors.debugger.engine` set to `vm`, the debugger runs the program on the VM instead. It shows
each task as a thread of its own, and evaluates any Fors expression (a lambda, a list, a call of a
function the program doesn't call) in the debug console, in watches and hovers, and in breakpoints'
conditions and log messages.

## Other editors

Any editor with LSP support can run `fors-language-server` over stdin and stdout for `*.fors` files
and `fors.project`. For highlighting, the TextMate grammar is in
`editors/vscode/syntaxes/fors.tmLanguage.json`.

In **Rider** (or another JetBrains IDE), install Red Hat's free **LSP4IJ** plugin and add a language
server under *Settings → Languages & Frameworks → Language Servers*, with the command
`fors-language-server` and the file name pattern `*.fors`. For highlighting, add the `editors/vscode`
folder under *Settings → Editor → TextMate Bundles*.
