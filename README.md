# Fors

Fors is a programming language I'm building to learn how languages work, all the way from the
lexer to native code. The name is Swedish for rapids, because data in Fors flows from left to
right:

```fors
use std.lists
use std.strings

"the quick brown fox jumps over the lazy dog"
  >> strings.words
  >> lists.filter(fn(word) { word >> length > 3 })
  >> for word { "{word}: {word >> length}" }
  >> for line { line >> print }
```

`a >> f(b)` is `f(a, b)`, and `-> name` binds whatever came before it, so names end up at the
end of a line instead of the start. It's statically typed, values don't change unless you say
`mut`, and there are no methods, just functions you pipe into.

```fors
enum Shape { Circle(radius: int), Rect(width: int, height: int) }

fn area(shape: Shape): int {
  shape >> match {
    Circle(radius) { 3 * radius * radius }
    Rect(width, height) { width * height }
  }
}

[Circle(radius: 2), Rect(width: 3, height: 4)] >> lists.map(area) >> lists.sum -> total
"total area: {total}" >> print

test "a rectangle's area" {
  Rect(width: 3, height: 4) >> area >> assert_eq(12)
}
```

The compiler is written in C#. Programs compile to native executables through LLVM (with a
small runtime in Rust), or to WebAssembly, and there's a bytecode VM that the tests, the
debugger and `fors run --trace` use. The standard library covers enough to write web
servers with it, which is what I mostly use it for.

It's still young, and things change when I find something that doesn't work well.

## Docs

The guide and the standard library reference are at <https://fors.sebastianvallin.se/docs/>.

## Installing

Releases for Linux x64, macOS (Apple silicon) and Windows x64 are on the
[releases page](https://github.com/forslang/fors/releases), and `ghcr.io/forslang/fors` is an image
to build Fors programs in. [Getting started](https://fors.sebastianvallin.se/docs/start/getting-started/)
has the steps for each system, and the docs explain
[deploying](https://fors.sebastianvallin.se/docs/tools/deploying/). Once installed,
`fors self update` moves to the latest release.

## Building it

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download), and for building programs
`clang` and `cargo`; without them, `fors run` and `fors test` fail and say so.

```sh
dotnet publish src/Fors.Cli -c Release
```

That gives you `src/Fors.Cli/bin/Release/net10.0/linux-x64/publish/Fors.Cli`. Link it as `fors`
somewhere on your `PATH` and keep the `Std` and `runtime` folders next to it. Then:

```sh
fors new hello
cd hello
fors run
```

`dotnet test` runs the compiler's tests.

## License

Licensed under either of [Apache License, Version 2.0](LICENSE-APACHE) or
[MIT license](LICENSE-MIT), at your option.
