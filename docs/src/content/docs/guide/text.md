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

## Numbers in another base

`std.math.to_base` writes an int in a base from 2 to 36, with lowercase letters past `9` and a
minus sign for a negative number, and `std.math.parse_base` reads one back as a `Result`. Letters
may be either case when reading, and a `-` or `+` may come first, but nothing else: no prefix such
as `0x`, and no spaces.

```fors
use std.math
123 >> math.to_base(8) >> print
-10 >> math.to_base(2) >> print
"FF" >> math.parse_base(16) >> print
"0xff" >> math.parse_base(16) >> print
```

```text title="Output"
173
-1010
Ok(255)
Err("can't read \"0xff\" as a number in base 16")
```

## Regular expressions

`std.regex` finds patterns in text. Compile a pattern once with `regex.compile`, which gives a
`Result` (a pattern can be wrong), and write it as a raw string so its backslashes stay as they
are. `find` gives the first match or none, `find_all` every match, `is_match` whether there is
one, and `full_match` the match of the whole text:

```fors
use std.regex

regex.compile(r"(?<year>\d{4})-(?<month>\d\d)") >> expect("a date pattern") -> date
"due 2026-12-10" >> regex.find(date) -> found
found ?>> regex.named("year") >> print
found ?>> regex.group(2) >> print
found ?>> then m { (m.start, m.end) } >> print
"2026-12, 2027-01" >> regex.find_all(date) >> std.lists.map(fn(m: regex.Match): string { m.text }) >> print
```

```text title="Output"
2026
12
(4, 11)
["2026-12", "2027-01"]
```

A match holds its text, where it starts and ends (counting characters, as `slice` does), and
what each group captured: `regex.group(m, 1)` by number, `regex.named(m, "year")` by name, none for
a group that took no part. `replace` and `replace_all` write a template in a match's place, `$1`
and `${name}` being what a group captured and `$$` a dollar sign; `replace_with` asks a function;
`split` cuts the text at every match; `escape` makes a pattern that matches a text exactly.

```fors
use std.regex

regex.compile(r"(\w+)=(\d+)") >> expect("a pair") -> pair
"x=1, y=22" >> regex.replace_all(pair, r"$2:$1") >> print
regex.compile(r",\s*") >> expect("a comma") -> comma
"a, b,c" >> regex.split(comma) >> print
"1+1" >> regex.escape >> print
```

```text title="Output"
1:x, 22:y
["a", "b", "c"]
1\+1
```

Patterns are Perl's, as Python and JavaScript have them: classes (`[a-z]`, `[^,]`, `\d`, `\w`,
`\s`), anchors (`^`, `$`, `\b`), groups (`(…)`, `(?:…)`, `(?<name>…)`), repeats (`*`, `+`, `?`,
`{2,5}`, and lazy ones with a `?` after), backreferences (`\1`, `\k<name>`), lookaround (`(?=…)`,
`(?!…)`, `(?<=…)`, `(?<!…)`) and the flags `(?i)`, `(?m)` and `(?s)`. `\d` and `\w` are ASCII;
`\s` is any white space. The first alternative that works wins. The engine is written in Fors and
remembers where it has failed, so a pattern without backreferences never takes exponential
time, however it is written (`(a*)*b` on a long run of `a`s is quick); one with backreferences
can.

A pattern known while writing the program can be compiled while compiling it, so a mistake in it
is found then rather than when the program runs:

```fors fragment
comptime regex.compile(r"\d+") >> expect("a number pattern") -> number
```
