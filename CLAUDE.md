# CLAUDE.md

Guidance for Claude Code working in this repository.

## What this is

Fors is a statically typed language built around the pipe: `a >> f(b)` is `f(a, b)`, and
`-> name` binds what came before it. The compiler is written in C# (.NET 10); programs compile
to native code through LLVM with a runtime in Rust (`runtime/`), or to WebAssembly. A bytecode VM
in `src/Fors/Runtime` is the reference implementation: every program must print the same on the
VM and natively, and the tests check that. Users don't run programs on the VM: `fors run` and
`fors test` build natively and fail without clang (`fors setup` says how to install it), and
`--vm` is hidden. The VM runs compile-time code and the tools built on it (the debugger,
`--hot`); `--trace` builds natively, tracing as the VM does.

## Layout

- `src/Fors`: the compiler, one folder per stage (`Lexing`, `Parsing`, `Syntax`, `Checking`,
  `Compiling`, `Runtime`, `Llvm`, `Formatting`), and the standard library in `Std/`, mostly
  written in Fors over the primitives in `Std/system.fors`.
- `src/Fors.Cli`: the `fors` command. `src/Fors.LanguageServer`: the language server and debug
  adapter. `editors/vscode`: the VS Code extension.
- `runtime/`: the Rust runtime linked into native executables.
- `tests/Fors.Tests`: xUnit tests. `examples/`: programs; one with a `.out` next to it must
  print exactly that.
- `docs/`: the documentation site (Astro Starlight, built with Bun).

## Building and testing

- `dotnet build`, `dotnet test`, or one class with `dotnet test --filter "FullyQualifiedName~LexerTests"`.
- Native tests need `clang` and `cargo`; `cargo build --release` and `cargo clippy` in `runtime/`.
- `dotnet publish src/Fors.Cli -c Release` gives the native `fors` command.
- After changing a doc comment in `Std/`, regenerate the reference with
  `fors doc docs/src/content/docs/reference/std` (a test fails otherwise).

## Conventions

- C#: 2-space indentation, file-scoped namespaces, as `.editorconfig` says.
- Names in Fors are snake_case; types are PascalCase. The standard library takes the value it
  works on as its first parameter, so the pipe can fill it.
- Errors are diagnostics with spans, reported and recovered from, never exceptions.
- A change to the language or the standard library updates the docs (`docs/`) and adds tests,
  on the VM and natively.
- Commit messages: a subject and a body saying what changed and why.

@../fors-notes/CLAUDE.md
