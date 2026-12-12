---
title: "Dates and times"
description: "std.time: moments, calendar dates and times, durations, and time zones by their IANA names."
---

`std.time` keeps apart what other libraries often mix up: a moment, which is
the same everywhere, and a date and time on a calendar, which depends on
where you are. Each kind of value has a module of its own:

| Module | Its type | What it is |
|---|---|---|
| `std.time.timestamps` | `Timestamp` | a moment: nanoseconds since 1970-01-01 UTC |
| `std.time.dates` | `Date` | a calendar date, `2026-11-12` |
| `std.time.times` | `Time` | a time of day, `14:30:00` |
| `std.time.date_times` | `DateTime` | a date and a time, without a time zone |
| `std.time.durations` | `Duration` | an amount of time |
| `std.time.zones` | `Zone` | a time zone, such as `Europe/Stockholm` |

## Moments and durations

```fors
use std.time.{timestamps, durations}

"2026-11-12T14:30:00Z" >> timestamps.parse >> expect("a moment") -> start
start >> timestamps.add(durations.minutes(90)) -> end
end >> timestamps.format >> print
timestamps.between(start, end) >> durations.to_seconds >> print
```

```text title="Output"
2026-11-12T16:00:00Z
5400
```

`timestamps.now()` is the current moment, and `timestamps.since(start)` how
long ago one was. Text with an offset, `2026-11-12T15:30:00+01:00`, parses to
the same moment as its UTC form.

## Dates

```fors
use std.time.dates

dates.new(2026, 1, 31) >> expect("a date") -> day
day >> dates.add_months(1) >> dates.format >> print
day >> dates.weekday >> print
dates.new(2026, 2, 30) >> print
```

```text title="Output"
2026-02-28
Saturday
Err("2026-02-30 is not a date")
```

Adding a month to a day the next month lacks gives that month's last day,
as most calendar libraries do.

## Time zones

A zone is found by its IANA name, and tells what its clocks show at any
moment, daylight saving included:

```fors
use std.time.{zones, timestamps}

zones.named("Europe/Stockholm") >> expect("a zone") -> sweden
["2026-01-15T12:00:00Z", "2026-07-15T12:00:00Z"] >> for text {
  text >> timestamps.parse >> expect("a moment") -> moment
  "{moment >> timestamps.format_in(sweden)} {moment >> timestamps.abbreviation_in(sweden)}" >> print
}
```

```text title="Output"
2026-01-15T13:00:00+01:00 CET
2026-07-15T14:00:00+02:00 CEST
```

`timestamps.to_zone(zone)` gives the `DateTime` a zone's clocks show, and
`timestamps.offset_in(zone)` how far they are from UTC then. A name that
isn't a zone is an error, with a hint when one is close:

```fors
use std.time.zones

zones.named("Europe/Stockolm") >> print
```

```text title="Output"
Err("there is no time zone named 'Europe/Stockolm' (did you mean 'Europe/Stockholm'?)")
```

`zones.utc` is UTC, and `zones.fixed(durations.hours(2))` a zone that is
always two hours ahead of it.

### The other way: a date and time in a zone

`timestamps.from_zone(zone)` gives the moment a date and time is in a zone.
Twice a year that isn't one moment: when the clocks go forward, some times
are skipped, and when they go back, some are shown twice. `from_zone` moves a
skipped time forward by the jump and takes the first of a time shown twice,
as Java's `java.time` and JavaScript's Temporal do. `timestamps.resolve_in`
gives both choices, to decide yourself:

```fors
use std.time.{zones, timestamps, date_times}
use std.time.timestamps.Resolved

zones.named("Europe/Stockholm") >> expect("a zone") -> sweden
["2026-03-29T02:30:00", "2026-10-25T02:30:00", "2026-07-01T12:00:00"] >> for text {
  text >> date_times.parse >> expect("a date and time") >> timestamps.resolve_in(sweden) >> match {
    Exactly(moment) { "exactly {moment >> timestamps.format_in(sweden)}" }
    Gap(earlier, later) { "skipped: {earlier >> timestamps.format_in(sweden)} or {later >> timestamps.format_in(sweden)}" }
    Twice(earlier, later) { "twice: {earlier >> timestamps.format_in(sweden)} and {later >> timestamps.format_in(sweden)}" }
  } >> print
}
```

```text title="Output"
skipped: 2026-03-29T01:30:00+01:00 or 2026-03-29T03:30:00+02:00
twice: 2026-10-25T02:30:00+02:00 and 2026-10-25T02:30:00+01:00
exactly 2026-07-01T12:00:00+02:00
```

### Days in a zone

`timestamps.start_of_day(date, zone)` is the first moment of a date there,
so the length of a day is the time to the next day's start: 23 or 25 hours
when the clocks change.

```fors
use std.time.{zones, timestamps, dates, durations}

zones.named("Europe/Stockholm") >> expect("a zone") -> sweden
[dates.new(2026, 3, 29), dates.new(2026, 10, 25)] >> for made {
  made >> expect("a date") -> day
  day >> timestamps.start_of_day(sweden) -> start
  day >> dates.add_days(1) >> timestamps.start_of_day(sweden) -> next
  "{day >> dates.format}: {(timestamps.between(start, next) >> durations.to_seconds) / 3600} hours" >> print
}
```

```text title="Output"
2026-03-29: 23 hours
2026-10-25: 25 hours
```

In a zone whose clocks jump past midnight, such as `America/Santiago`, a day
starts when they jump.

### The machine's zone

`zones.local()` is the machine's own zone: the one the `TZ` environment
variable names, else the system's setting (`/etc/localtime`, or Windows'
own). `timestamps.to_local`, `from_local`, `format_local` and `dates.today`
use it. It is worked out the first time a program asks and kept, as Go does,
so a program that changes it while running won't see the change.

`TZ` may be an IANA name (`Europe/Stockholm`), a POSIX rule
(`CET-1CEST,M3.5.0,M10.5.0/3`) or a TZif file's path; set but empty, or
anything else, it means UTC, as the C library takes it.

### Where the zones come from

A zone is read from the system's tz database, `/usr/share/zoneinfo`, when it
has one, so it follows the system's updates. Fors also carries a copy of the
database (`zones.version()` says which release), which it uses where the
system has none: on Windows, in WebAssembly and in containers without
tzdata. The environment variable `FORS_TZDATA` chooses: `embedded` for only
Fors's copy (the same answers everywhere), `system` for only the system's,
or a folder of TZif files.
