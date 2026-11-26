---
title: "Tasks and channels"
description: "Structured concurrency with std.tasks."
---

:::caution[Experimental]
Tasks work on both backends. Natively they run in parallel on every core; on the VM they take
turns. The API may still change.
:::

`std.tasks` runs work side by side. There is no `async` or `await`: waiting is an ordinary call,
and a task waiting on a socket, a timer or a channel lets the others run.

## Running work side by side

The common cases are one call. `tasks.map` is `lists.map` with every item in a task of its own,
giving the results in the items' order. `tasks.both` runs two functions side by side:

```fors
use std.tasks

fn square(n: int): int { n * n }

[1, 2, 3, 4] >> tasks.map(square) >> print

tasks.both(fn() { 20 + 1 }, fn() { "two" }) -> (a, b)
a >> print
b >> print
```

```text title="Output"
[1, 4, 9, 16]
21
two
```

In a web server, that is `urls >> tasks.map(http.get)`, or loading a user and their orders at the
same time.

## Scopes

Every task belongs to a **scope**, and a scope doesn't end until its tasks have. A task can't be
forgotten, and its failure always reaches someone. `tasks.scope` runs a function with a new
scope. `tasks.spawn` starts a task in it, and `tasks.wait` waits for its value:

```fors
use std.tasks

tasks.scope(fn(scope) {
  scope >> tasks.spawn(fn() { 6 * 7 }) -> answer
  "working beside it" >> print
  answer >> tasks.wait
}) >> print
```

```text title="Output"
working beside it
42
```

A runtime error in a task cancels the other tasks of its scope, and `tasks.scope` fails with the
same error, at its own place. `panics.recover` around the scope can catch it. Expected failures
are values: a task gives back a `Result`.

## Channels

Tasks talk through channels. `tasks.channel()` gives a sender and a receiver. A message is a
copy, so tasks never share anything that changes. `tasks.send` never waits.
`tasks.receive` waits for the next message, and gives none once the channel is closed and
empty. `tasks.messages` reads them as a sequence:

```fors
use std.tasks

tasks.channel() -> (jobs, inbox)

tasks.scope(fn(scope) {
  scope >> tasks.spawn(fn() {
    0 -> mut total
    inbox >> tasks.messages >> for n { total + n => total }
    total
  }) -> worker

  1..=10 >> for n { jobs >> tasks.send(n) }
  jobs >> tasks.close
  worker >> tasks.wait
}) >> print
```

```text title="Output"
55
```

Several tasks may send on one channel, and several may receive from it: four workers reading one
receiver share its jobs.

## State lives in a task

A task can't use the program's `mut` globals (see below). State that several tasks change lives
in a task that owns it, and the others send it messages. `tasks.ask` sends a message carrying a
reply channel and waits for the answer:

```fors
use std.tasks

enum Counter { Hit, Count(reply: tasks.Sender[int]) }

tasks.channel() -> (counter, inbox)

tasks.scope(fn(scope) {
  scope >> tasks.spawn(fn() {
    0 -> mut hits
    inbox >> tasks.messages >> for message {
      message >> match {
        Hit { hits + 1 => hits }
        Count(reply) { reply >> tasks.send(hits) }
      }
    }
  }) -> _

  1..=3 >> for _ { counter >> tasks.send(Hit) }
  counter >> tasks.ask(fn(reply) { Count(reply: reply) }) -> seen
  counter >> tasks.close
  seen
}) >> print
```

```text title="Output"
3
```

The counter handles one message at a time, so two hits can never be counted as one.

## Timeouts and cancelling

`tasks.timeout` runs work as a task and gives its value, or none if it takes too long, cancelling
it:

```fors
use std.tasks
use std.time.durations

tasks.timeout(durations.milliseconds(50), fn() {
  durations.seconds(5) >> durations.sleep
  "done"
}) -> result
result ?? "took too long" >> print
```

```text title="Output"
took too long
```

`tasks.cancel` cancels a task. A cancelled task stops at its next waiting point: waiting for a
task or a message, a sleep, a socket.

## Why tasks can't use mut globals

In a program that runs tasks, code a task could run can't read or change a `mut` global:

```fors fragment
use std.tasks

0 -> mut hits

[1, 2] >> tasks.map(fn(n) {
  hits + 1 => hits
  n
}) -> doubled
```

```text title="Error"
error: a task can't use the mut global 'hits'
```

Two tasks computing `hits + 1` from the same value would lose a hit. Instead of locks, the
language rules it out, so a data race can't happen. That covers the work given to `tasks.spawn`,
`map`, `both`, `timeout` and `std.http`'s handlers, and every lambda and function used as a value
in such a program, since a function value can travel to a task. Immutable globals are fine.

## Deadlocks

When every task is waiting for another and nothing outside the program (a timer, a socket) can
wake one, that is a runtime error rather than a hang:
`every task is waiting for another, so none can go on (a deadlock)`.

## Not yet

- A `for` directly over a receiver (write `inbox >> tasks.messages >> for m { … }`).
- Bounded channels, and waiting on several channels at once.
