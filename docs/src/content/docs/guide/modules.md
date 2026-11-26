---
title: "Modules and projects"
description: "Files as modules, use, pub and fors.project."
---

## Projects

A folder with a `fors.project` file is a project:

```fors fragment
Project(name: "shop")
```

`fors run` with no file runs the project's `main.fors`, and module paths start from the
project's folder. `fors new <name>` makes a project.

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

A module can pass on names from another with `pub use`:

```fors fragment
pub use shared.text.{shout, Note}
```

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

`std` is reserved: `use strings` always means a file of your own, and `use std.strings` the
standard one. See the [standard library reference](../../reference/std/) for every module.
