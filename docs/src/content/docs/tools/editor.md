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

### Running, building and testing

- The **run button** in the editor's title runs the open file. On `fors.project`, it runs the
  project.
- **Fors: Run Project**, **Fors: Build Project** and **Fors: Test File** are in the command palette.
  The build task is the default build, so Ctrl+Shift+B works.
- A `tasks.json` entry of type `fors` can run, build or test any file, debug or release.

Errors from tasks land in the Problems panel.

### The debugger

Press **F5** on a Fors file to debug it, with no setup. A `launch.json` configuration without a
`program` debugs the project's main file. The debugger supports:

- breakpoints, with conditions, hit counts and log messages (`{expressions}` in them are filled
  in)
- step over, into and out
- the call stack, with each task as a thread of its own
- locals and globals, with lists, maps and structs expandable
- the debug console, watches and hovers, which evaluate any expression while paused

The debugger runs the program on the VM.

## Other editors

Any editor with LSP support can run `fors-language-server` over stdin and stdout for `*.fors` files
and `fors.project`. For highlighting, the TextMate grammar is in
`editors/vscode/syntaxes/fors.tmLanguage.json`.

In **Rider** (or another JetBrains IDE), install Red Hat's free **LSP4IJ** plugin and add a language
server under *Settings → Languages & Frameworks → Language Servers*, with the command
`fors-language-server` and the file name pattern `*.fors`. For highlighting, add the `editors/vscode`
folder under *Settings → Editor → TextMate Bundles*.
