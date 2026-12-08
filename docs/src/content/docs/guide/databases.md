---
title: "Databases"
description: "std.sqlite: tables in a file, read and changed with SQL, rows read into structs."
---

`std.sqlite` stores data in an SQLite database: tables in a file (or in memory),
read and changed with SQL. SQLite is built into Fors, so there is nothing to
install. It isn't available in a WebAssembly build.

## Opening a database and making tables

`sqlite.open(path)` opens a database file, making it when it isn't there, and
`sqlite.memory()` makes one that lives in memory only. `script` runs SQL that
may hold several statements, such as the tables a program needs:

```fors fragment
use std.sqlite

fn connect(): Result[sqlite.Db, sqlite.SqlError] {
  sqlite.open("app.db")? -> db
  db >> sqlite.script("create table if not exists users (id integer primary key, name text not null unique, email text)")?
  Ok(db)
}
```

Each of these gives a `Result`, with a `sqlite.SqlError` as its error, so `?`
passes a failure on from a function returning a `Result`. In top-level code `?`
stops the program with the error instead, and `expect` does so with a message of
your own: `sqlite.open("app.db") >> expect("can't open the database") -> db`.

## Changing rows

`execute` runs an insert, update or delete. Its parameters fill the SQL's `?`s
in order: one value, a tuple of them, or `none` when there are none. A `none`
inside a tuple is NULL. It gives a `Change`, how many rows changed and the id
of the last row inserted:

```fors
use std.sqlite

fn setup(): Result[sqlite.Db, sqlite.SqlError] {
  sqlite.memory()? -> db
  db >> sqlite.script("create table users (id integer primary key, name text not null unique, email text)")?
  db >> sqlite.execute("insert into users (name, email) values (?, ?)", ("Ada", "ada@example.com"))? >> print
  db >> sqlite.execute("insert into users (name, email) values (?, ?)", ("Grace", none))? >> print
  Ok(db)
}

setup() -> _
```

```text title="Output"
Change(rows: 1, last_id: 1)
Change(rows: 1, last_id: 2)
```

## Reading rows

`query` reads its rows into the type wanted where it stands. For a struct, each
field is read from the column of its name: a field with a default may be
missing from the query, an optional field is none for NULL, and a `bool` is 0
or 1. `@sqlite.Column(name: …)` reads a field from a column of another name.
For any other type, the query gives one column and each row is its value.
`query_one` gives the first row, or none:

```fors
use std.sqlite

struct User { id: int, name: string, email: string? = none }

fn go(): Result[none, sqlite.SqlError] {
  sqlite.memory()? -> db
  db >> sqlite.script("create table users (id integer primary key, name text not null, email text)")?
  db >> sqlite.execute("insert into users (name, email) values (?, ?)", ("Ada", "ada@example.com"))? -> _
  db >> sqlite.execute("insert into users (name) values (?)", "Grace")? -> _

  db >> sqlite.query("select id, name, email from users where id > ?", 0)? -> users: [User]
  users >> print
  db >> sqlite.query("select count(*) from users", none)? -> counts: [int]
  counts >> print
  db >> sqlite.query_one("select name from users where id = ?", 2)? -> name: string?
  name >> print
  Ok(none)
}

go() -> _
```

```text title="Output"
[User(id: 1, name: "Ada", email: "ada@example.com"), User(id: 2, name: "Grace", email: none)]
[2]
Grace
```

A field whose type a column can't hold (a list, say) is a compile error at the
query, as is reading rows into such a type. `rows` gives rows as they are, each
column's `sqlite.Value` by its name, for a query whose shape isn't known.

## Times

The types of `std.time` can be parameters and fields too. A `Timestamp` is
written as SQLite writes its own times, in UTC with a space
(`2026-12-08 14:30:00.25`), so it sorts and compares with `datetime('now')`
and a column defaulting to `current_timestamp`. It is read back from that, from
text with a zone (`…Z`, `…+01:00`), or from seconds since 1970, as
`unixepoch()` gives. A `DateTime` is written the same way without the UTC, a
`Date` as `2026-12-08`, a `Time` as `14:30:00` and a `Duration` as its
nanoseconds:

```fors
use std.sqlite
use std.time.timestamps

struct Post { title: string, created_at: timestamps.Timestamp }

fn go(): Result[none, sqlite.SqlError] {
  sqlite.memory()? -> db
  db >> sqlite.script("create table posts (title text, created_at text not null default current_timestamp)")?
  timestamps.Timestamp(nanoseconds: 1765203000250000000) -> at
  db >> sqlite.execute("insert into posts values (?, ?)", ("Hello", at))? -> _
  db >> sqlite.query("select created_at from posts", none)? -> raw: [string]
  raw >> print
  db >> sqlite.query("select * from posts", none)? -> posts: [Post]
  posts >> for post { "{post.title} {post.created_at >> timestamps.format}" >> print }
  Ok(none)
}

go() -> _
```

```text title="Output"
["2025-12-08 14:10:00.25"]
Hello 2025-12-08T14:10:00.25Z
```

## Failures

A `SqlError` has a `kind` and SQLite's message. The kinds are `CantOpen`,
`Constraint` (a unique, not null, foreign key or check constraint broken),
`Busy`, `Invalid` (SQL that can't run: its syntax, or a table or column that
isn't there), `Mismatch` (a column that doesn't fit what it is read into, or
parameters that don't fit the SQL) and `Other`. A web handler can answer a
`Constraint` as a conflict, for example.

## Transactions

`transaction` runs work whose changes are kept together: all of them when it
gives `Ok`, none when it gives `Err`. A runtime error inside also undoes them,
and then goes on as it was, so a server's request still fails with its own
message but leaves the database clean:

```fors
use std.sqlite

fn go(): Result[none, sqlite.SqlError] {
  sqlite.memory()? -> db
  db >> sqlite.script("create table items (name text unique)")?
  db >> sqlite.transaction(fn(db) {
    db >> sqlite.execute("insert into items values (?)", "a")?
    db >> sqlite.execute("insert into items values (?)", "a")
  }) >> print
  db >> sqlite.query("select count(*) from items", none)? -> counts: [int]
  counts >> print
  Ok(none)
}

go() -> _
```

```text title="Output"
Err(SqlError(kind: Constraint, message: "UNIQUE constraint failed: items.name"))
[0]
```

## Tasks

A connection takes one call at a time, so tasks may share one. A transaction on
a shared connection sees the other tasks' statements too, so a task that needs
one should open a connection of its own.
