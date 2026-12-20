namespace Fors.Tests;

// std.sqlite: SQLite through its own small API, rows read into the type
// wanted where a query stands (a struct by its fields' names, or one
// column's values), parameters as one value, a tuple or none, and
// transactions that roll back on an Err or a runtime error (which then goes
// on). See LlvmTests for the same programs compiled natively.
public sealed class SqliteTests : IDisposable
{
  private readonly string _folder = Directory.CreateTempSubdirectory("fors-sqlite-").FullName;

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run("use std.sqlite\n" + source, output);
    Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.Span.Start.Line}:{e.Span.Start.Column} {e.MessageWithHint}")));
    return output.ToString();
  }

  private static IReadOnlyList<Diagnostic> Errors(string source) =>
    Pipeline.Compile("use std.sqlite\n" + source).Diagnostics;

  private const string Users = """
    struct User { id: int, name: string, email: string? = none, admin: bool = false }

    fn setup(): Result[sqlite.Db, sqlite.SqlError] {
      sqlite.memory()? -> db
      db >> sqlite.script("create table users (id integer primary key, name text not null unique, email text, admin integer not null default 0)")?
      db >> sqlite.execute("insert into users (name, email) values (?, ?)", ("Ada", "ada@example.com"))? -> _
      db >> sqlite.execute("insert into users (name, email) values (?, ?)", ("Grace", none))? -> _
      Ok(db)
    }

    """;

  [Fact]
  public void Rows_AreReadIntoTheStructWanted_ByTheirColumnsNames()
  {
    Assert.Equal("""
      Ok([User(id: 1, name: "Ada", email: "ada@example.com", admin: false), User(id: 2, name: "Grace", email: none, admin: false)])

      """, Run(Users + """
      fn all(): Result[[User], sqlite.SqlError] {
        setup()? -> db
        db >> sqlite.query("select id, name, email, admin from users order by id", none)
      }
      all() >> print
      """));
  }

  [Fact]
  public void OneColumnsValues_AndOneRow_AndRowsAsTheyAre()
  {
    Assert.Equal("""
      [2]
      Ada
      none
      [["id": Int(2), "name": Text("Grace")]]

      """, Run(Users + """
      fn go(): Result[none, sqlite.SqlError] {
        setup()? -> db
        db >> sqlite.query("select count(*) from users", none)? -> counts: [int]
        counts >> print
        db >> sqlite.query_one("select name from users where id = ?", 1)? -> name: string?
        name ?? "?" >> print
        db >> sqlite.query_one("select name from users where id = ?", 9)? -> missing: string?
        missing >> print
        db >> sqlite.rows("select id, name from users order by id desc limit 1", none)? >> print
        Ok(none)
      }
      go() -> _
      """));
  }

  [Fact]
  public void Execute_GivesWhatItChanged()
  {
    Assert.Equal("Change(rows: 1, last_id: 3)\nChange(rows: 3, last_id: 3)\n", Run(Users + """
      fn go(): Result[none, sqlite.SqlError] {
        setup()? -> db
        db >> sqlite.execute("insert into users (name) values (?)", "Edsger")? >> print
        db >> sqlite.execute("update users set admin = ?", true)? >> print
        Ok(none)
      }
      go() -> _
      """));
  }

  [Fact]
  public void Columns_AreConverted_AndRenamed()
  {
    Assert.Equal("""
      Ok([P(name: "ada", score: 3.0, data: bytes([1, 2]), raw: Float(1.5), enabled: true)])

      """, Run("""
      struct P { @sqlite.Column(name: "user_name") name: string, score: float, data: bytes, raw: sqlite.Value, enabled: bool }
      fn go(): Result[[P], sqlite.SqlError] {
        sqlite.memory()? -> db
        db >> sqlite.query("select 'ada' as user_name, 3 as score, x'0102' as data, 1.5 as raw, 1 as enabled", none)
      }
      go() >> print
      """));
  }

  [Fact]
  public void Failures_AreTheirKinds()
  {
    Assert.Equal("""
      Constraint: UNIQUE constraint failed: users.name
      Invalid: no such column: nope
      Mismatch: the SQL takes 2 parameters, but 1 were given
      Mismatch: the query gives no column 'admin'
      Mismatch: 'name' holds text, not an int
      Mismatch: the query gives 2 columns, but one is read

      """, Run(Users + """
      struct Strict { id: int, admin: bool }
      fn shown[T](result: Result[T, sqlite.SqlError]) {
        result >> match {
          Ok(_) { "no error" >> print }
          Err(e) { "{e.kind}: {e.message}" >> print }
        }
      }
      fn go(): Result[none, sqlite.SqlError] {
        setup()? -> db
        db >> sqlite.execute("insert into users (name) values (?)", "Ada") >> shown
        db >> sqlite.query("select nope from users", none) -> bad: Result[[int], sqlite.SqlError]
        bad >> shown
        db >> sqlite.execute("insert into users (name, email) values (?, ?)", "Ada") >> shown
        db >> sqlite.query("select id from users", none) -> strict: Result[[Strict], sqlite.SqlError]
        strict >> shown
        db >> sqlite.query("select name from users", none) -> ints: Result[[int], sqlite.SqlError]
        ints >> shown
        db >> sqlite.query("select id, name from users", none) -> two: Result[[int], sqlite.SqlError]
        two >> shown
        Ok(none)
      }
      go() -> _
      """));
  }

  [Fact]
  public void ATransaction_KeepsItsChangesOnOk_AndUndoesThemOnErrOrARuntimeError()
  {
    Assert.Equal("""
      Ok(Change(rows: 1, last_id: 2))
      2
      Err(SqlError(kind: Constraint, message: "UNIQUE constraint failed: items.name"))
      2
      rolled back after: no fifth item
      2

      """, Run("""
      use std.panics
      fn count(db: sqlite.Db): int {
        db >> sqlite.query("select count(*) from items", none) >> match {
          Ok(counts) { counts >> get(0) ?? -1 }
          Err(_) { -1 }
        }
      }
      fn go(): Result[none, sqlite.SqlError] {
        sqlite.memory()? -> db
        db >> sqlite.script("create table items (name text unique)")?
        db >> sqlite.transaction(fn(db) {
          db >> sqlite.execute("insert into items values (?)", "a")?
          db >> sqlite.execute("insert into items values (?)", "b")
        }) >> print
        db >> count >> print
        db >> sqlite.transaction(fn(db) {
          db >> sqlite.execute("insert into items values (?)", "c")?
          db >> sqlite.execute("insert into items values (?)", "a")
        }) >> print
        db >> count >> print
        fn() {
          db >> sqlite.transaction(fn(db) {
            db >> sqlite.execute("insert into items values (?)", "d")?
            [1] >> get(5) >> expect("no fifth item") -> _
            Ok(1)
          }) -> _
        } >> panics.recover >> match {
          Ok(_) { "no error?" >> print }
          Err(p) { "rolled back after: {p.message}" >> print }
        }
        db >> count >> print
        Ok(none)
      }
      go() -> _
      """));
  }

  [Fact]
  public void Times_AreWrittenAsSQLiteWritesItsOwn_AndReadBack()
  {
    Assert.Equal("""
      [["at": Text("2025-12-08 14:10:00.25"), "clock": Text("09:30:00"), "day": Text("2026-12-08"), "took": Int(3000000000)]]
      a 2025-12-08T14:10:00.25Z 2026-12-08 true
      b 2026-12-08T10:00:00Z none false
      c 2025-12-08T10:00:00Z none false
      d 2026-12-08T10:00:00Z none false
      [1]
      Err(SqlError(kind: Mismatch, message: "'at' holds text, not a timestamp"))

      """, Run("""
      use std.time.{dates, durations, times, timestamps}
      struct Post {
        title: string
        at: timestamps.Timestamp
        day: dates.Date? = none
        clock: times.Time? = none
        took: durations.Duration? = none
      }
      fn go(): Result[none, sqlite.SqlError] {
        sqlite.memory()? -> db
        db >> sqlite.script("create table posts (title text, at text not null default current_timestamp, day text, clock text, took integer)")?
        timestamps.Timestamp(nanoseconds: 1765203000250000000) -> at
        db >> sqlite.execute("insert into posts values (?, ?, ?, ?, ?)",
          ("a", at, dates.new(2026, 12, 8) >> expect("a date"), times.new(9, 30, 0) >> expect("a time"), durations.seconds(3)))? -> _
        db >> sqlite.rows("select at, day, clock, took from posts", none)? >> print
        # With a zone, as seconds (in a text column, as SQLite keeps them),
        # and as SQLite writes its own times, in UTC.
        db >> sqlite.execute("insert into posts (title, at) values (?, ?)", ("b", "2026-12-08T11:00:00+01:00"))? -> _
        db >> sqlite.execute("insert into posts (title, at) values (?, ?)", ("c", 1765188000))? -> _
        db >> sqlite.execute("insert into posts (title, at) values ('d', '2026-12-08 10:00:00')", none)? -> _
        db >> sqlite.query("select * from posts order by title", none)? -> posts: [Post]
        posts >> for p {
          "{p.title} {p.at >> timestamps.format} {p.day ?>> dates.format} {p.took == durations.seconds(3)}" >> print
        }
        # Comparable with SQLite's own times.
        db >> sqlite.query("select count(*) from posts where title != 'c' and at < datetime('2026-01-01')", none)? -> early: [int]
        early >> print
        db >> sqlite.execute("insert into posts (title, at) values ('e', 'never')", none)? -> _
        db >> sqlite.query("select * from posts where title = 'e'", none) -> bad: Result[[Post], sqlite.SqlError]
        bad >> print
        Ok(none)
      }
      go() >> expect("failed")
      """));
  }

  [Fact]
  public void AFilesDatabase_IsThereWhenOpenedAgain()
  {
    var path = Path.Combine(_folder, "app.db").Replace('\\', '/');
    Assert.Equal("[\"kept\"]\n", Run($$"""
      fn go(): Result[none, sqlite.SqlError] {
        sqlite.open("{{path}}")? -> db
        db >> sqlite.script("create table notes (text text)")?
        db >> sqlite.execute("insert into notes values (?)", "kept")? -> _
        db >> sqlite.close
        sqlite.open("{{path}}")? -> again
        again >> sqlite.query("select text from notes", none)? -> texts: [string]
        texts >> print
        again >> sqlite.close
        Ok(none)
      }
      go() -> _
      """));
  }

  [Fact]
  public void WhatACantBeReadInto_IsACompileErrorAtTheQuery()
  {
    var errors = Errors("""
      struct Bad { id: int, tags: [string] }
      fn f(db: sqlite.Db): Result[none, sqlite.SqlError] {
        db >> sqlite.query("select 1", none)? -> rows: [Bad]
        db >> sqlite.query("select 1", none)? -> lists: [[int]]
        Ok(none)
      }
      """);

    Assert.Contains(errors, e => e.Message == "'tags' is a [string], which a column can't be read into"
                                 && e.Span.Start.Line == 4);
    Assert.Contains(errors, e => e.Message == "a row can't be read into [int]: read it into a struct, or one column's values"
                                 && e.Span.Start.Line == 5);
  }

  [Fact]
  public void AnOpenFailure_IsCantOpen()
  {
    var path = Path.Combine(_folder, "no", "such", "folder", "app.db").Replace('\\', '/');
    Assert.Equal("CantOpen\n", Run($$"""
      sqlite.open("{{path}}") >> match {
        Ok(_) { "opened?" >> print }
        Err(e) { e.kind >> print }
      }
      """));
  }
}
