---
title: "Logging"
description: "std.log: levels, fields, named loggers, text or JSON lines, and where they go."
---

`std.log` writes log lines: a time, a level, a message and fields. Lines are
for people by default, and one JSON object each for log collectors when the
environment asks. Each line is written at once, so lines from tasks running
side by side never mix.

## Logging a line

The functions named after the levels log through the default logger:

```fors fragment
use std.log

"server started" >> log.info_with([log.field("port", 8080), log.field("host", "0.0.0.0")])
"cache miss" >> log.debug_with([log.field("url", url)])
"smhi answered 503" >> log.warn
```

which writes, to the error output (stderr):

```text
2026-12-11T10:15:02.123Z INFO  server started port=8080 host=0.0.0.0
2026-12-11T10:15:02.130Z WARN  smhi answered 503
```

The levels, least important first, are `trace`, `debug`, `info`, `warn` and
`error`; `log.info(message)` logs a message, `log.info_with(message, fields)`
a message with fields. A field is a name and any value that can be JSON:
numbers, text, bools, lists, and your own types deriving `json.Jsonable`.

## Choosing what is written

The default logger is set from the environment when the program starts:

- `LOG_LEVEL` is the least important level written: `info` without it, or
  `trace`, `debug`, `warn`, `error` or `off`. After it come levels for named
  loggers, the most specific name winning: `LOG_LEVEL=info,smhi=debug` writes
  debug lines from the logger named `smhi` and those under it (`smhi.client`),
  and info lines and up from the rest.
- `LOG_FORMAT=json` writes each line as one JSON object, its fields in order:
  `{"time":"…","level":"info","msg":"server started","port":8080}`.

A [.env file or run_env](../modules/#environment-variables-for-development)
sets them while developing with `fors run`.

## Loggers of your own

A `log.Logger` is a value like any other, made where the program starts and
passed to what needs it, such as a Sluss service. `log.from_env()` is the
default logger to start from, or make one with the fields you want:

```fors
use std.log
use std.log.{Logger}

Logger(level: log.Debug, sink: log.Stdout, time: false) -> root
root >> log.named("smhi") -> smhi
smhi >> log.with_fields([log.field("request", 7)]) -> request_log

request_log >> log.debug_to("cache miss", [log.field("url", "https://example.com/a")])
request_log >> log.error_to("smhi is down", [log.field("status", 503)])
```

```text title="Output"
DEBUG smhi: cache miss request=7 url=https://example.com/a
ERROR smhi: smhi is down request=7 status=503
```

- `log.named(logger, name)` gives the logger for a part of the program: its
  name goes on every line, and the levels for names apply to it.
- `log.with_fields(logger, fields)` gives a logger writing those fields on every
  line, such as a request's id.
- `log.debug_to(logger, message, fields)`, and `trace_to`, `info_to`,
  `warn_to` and `error_to`, log a line through it (`[]` for no fields);
  `log.log(logger, level, message, fields)` takes the level as a value.
- `log.enabled(logger, level)` says whether a level would be written, for
  skipping work only a line would use.

A `Logger` holds:

| Field | Default | What it is |
| --- | --- | --- |
| `level` | `Info` | the least important level written (`Off` writes nothing) |
| `name` | `""` | its name, set by `named` |
| `rules` | `[]` | levels for names under it, as `LOG_LEVEL` gives them |
| `fields` | `[]` | fields written on every line |
| `format` | `Text` | `Text` or `Json` |
| `sink` | `Stderr` | where lines go |
| `time` | `true` | `false` leaves the time out, for platforms that add their own |

## Where lines go

A logger's `sink` is `log.Stderr`, `log.Stdout`, `log.File("app.log")`
(appending a line at a time), or `log.To(f)`, which gives each entry to a
function. An entry holds the time, level, logger name, message and fields, and
`log.formatted(entry, format, time)` writes it as a line, so a function can do
anything with it, such as send it to a task that writes lines in batches, or
collect them in a test:

```fors
use std.log
use std.log.{Logger, Entry}
use std.tasks

tasks.channel() -> (out, inbox)
Logger(sink: log.To(fn(e: Entry) { out >> tasks.send(e.message) })) -> logger
logger >> log.warn_to("disk almost full", [])
out >> tasks.close
inbox >> for m { m } >> print
```

```text title="Output"
["disk almost full"]
```

## Requests

`http.logged` logs each request a server answers through the default logger,
named `http`, and `http.logged_to(logger)` through one of your own (see
[Web servers](../servers/#middleware)).
