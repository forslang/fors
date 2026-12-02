---
title: "Text"
description: "Strings, interpolation, text blocks and std.strings."
---

## Strings

Text is written in double quotes, with `\n`, `\t`, `\"` and `\\` for line breaks, tabs,
quotes and backslashes. `++` joins texts:

```fors
"one" ++ " " ++ "two" >> print
```

```text title="Output"
one two
```

`++` doesn't convert anything: `"n = " ++ 5` is an error. Use `5 >> string`, or interpolation.

## Interpolation

Any expression in `{…}` inside a string is written into it, as `print` would show it:

```fors
"Ada" -> name
[1, 2] -> scores
"{name} has {scores >> length} scores: {scores}" >> print
```

```text title="Output"
Ada has 2 scores: [1, 2]
```

`\{` writes a brace itself.

## Text over several lines

A `"""` block starts on the next line and ends at a `"""` on a line of its own. The closing
line's indentation is taken off every line, so the block can be indented with the code:

```fors
fn poem(): string {
  """
    Roses are red,
    the pipe goes on.
    """
}

poem() >> print
```

```text title="Output"
Roses are red,
the pipe goes on.
```

## Raw text

An `r` right before the quote makes raw text: no escapes and no `{…}`, so CSS, JSON, paths and
patterns are written as they are. `r"…"` stays on one line and can't hold a quote; `r"""` works
as a block:

```fors
r"C:\temp\{name}" >> print

fn css(): string {
  r"""
    body { margin: 0 }
    .card { padding: 1rem }
    """
}

css() >> print
```

```text title="Output"
C:\temp\{name}
body { margin: 0 }
.card { padding: 1rem }
```

## Characters and length

`length` counts characters (Unicode code points), so an emoji is one. A string can't be looped
over directly; `strings.chars` gives a list of its characters:

```fors
use std.strings

"hé👋" >> length >> print
"hé👋" >> strings.chars >> print
```

```text title="Output"
3
["h", "é", "👋"]
```

## std.strings

```fors
use std.strings

"  The Quick Fox  " -> text

text >> strings.trim >> print
text >> strings.words >> print
text >> strings.trim >> strings.upper >> print
text >> strings.replace("Quick", "Slow") >> strings.trim >> print
["a", "b", "c"] >> strings.join("-") >> print
"a1b22c333" >> strings.ints >> print
```

```text title="Output"
The Quick Fox
["The", "Quick", "Fox"]
THE QUICK FOX
The Slow Fox
a-b-c
[1, 22, 333]
```

## Numbers from text

`int` reads a number and stops the program on text that isn't one. `parse_int` gives a
[Result](../errors/) instead, for text that may be wrong:

```fors
"42" >> int >> print
"4x" >> parse_int >> print
```

```text title="Output"
42
Err("can't convert \"4x\" to int")
```
