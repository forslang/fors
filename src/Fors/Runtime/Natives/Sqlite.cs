using System.Collections.Concurrent;
using SQLitePCL;

namespace Fors.Runtime.Natives;

// std.system's SQLite primitives, which std.sqlite is written over in Fors:
// SQLite's own small C API (open, prepare, bind, step, read a column,
// finalize), connections and statements as numbers that never leave the
// standard library. A connection is opened serialized, so tasks sharing one
// take turns. Errors are a Result's (kind, message): cant_open, constraint,
// busy, invalid (SQL that can't be prepared: its syntax, an unknown table or
// column) or other.
internal static class Sqlite
{
  private static readonly Lazy<bool> Initialized = new(() =>
  {
    Batteries_V2.Init();
    return true;
  });

  private static readonly ConcurrentDictionary<long, sqlite3> Connections = new();

  // Each statement with the connection it was prepared on, whose error it
  // reports.
  private static readonly ConcurrentDictionary<long, (sqlite3 Connection, sqlite3_stmt Statement)> Statements = new();

  private static long _next;

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    // A database file, made when it isn't there; ":memory:" for one in
    // memory only.
    Native("sqlite_open", 1, (_, arguments) =>
    {
      var ready = Initialized.Value;
      System.Diagnostics.Debug.Assert(ready);
      var path = arguments[0].AsString;
      var code = raw.sqlite3_open_v2(path, out var connection,
        raw.SQLITE_OPEN_READWRITE | raw.SQLITE_OPEN_CREATE | raw.SQLITE_OPEN_FULLMUTEX, null);
      if (code != raw.SQLITE_OK)
      {
        var message = connection is null ? raw.sqlite3_errstr(code).utf8_to_string() : Message(connection);
        connection?.Close();
        return Files.Failure("cant_open", message);
      }

      var id = Interlocked.Increment(ref _next);
      Connections[id] = connection;
      return Results.Ok(Value.Int(id));
    }),

    Native("sqlite_close", 1, (_, arguments) =>
    {
      if (Connections.TryRemove(arguments[0].AsInt, out var connection))
      {
        foreach (var (id, statement) in Statements.Where(s => ReferenceEquals(s.Value.Connection, connection)).ToList())
        {
          Statements.TryRemove(id, out var removed);
          System.Diagnostics.Debug.Assert(ReferenceEquals(removed.Statement, statement.Statement));
          statement.Statement.Close();
        }

        connection.Close();
      }

      return Value.None;
    }),

    // Runs SQL that may hold several statements and gives no rows.
    Native("sqlite_exec", 2, (_, arguments) =>
    {
      var connection = ConnectionOf(arguments[0]);
      var code = raw.sqlite3_exec(connection, arguments[1].AsString);
      return code == raw.SQLITE_OK ? Results.Ok(Value.None) : Failure(connection, code);
    }),

    Native("sqlite_prepare", 2, (_, arguments) =>
    {
      var connection = ConnectionOf(arguments[0]);
      var code = raw.sqlite3_prepare_v2(connection, arguments[1].AsString, out var statement);
      if (code != raw.SQLITE_OK)
      {
        statement?.Close();
        return Failure(connection, code, prepare: true);
      }

      if (statement is null)
      {
        return Files.Failure("invalid", "the SQL holds no statement");
      }

      var id = Interlocked.Increment(ref _next);
      Statements[id] = (connection, statement);
      return Results.Ok(Value.Int(id));
    }),

    Native("sqlite_parameter_count", 1, (_, arguments) =>
      Value.Int(raw.sqlite3_bind_parameter_count(StatementOf(arguments[0]).Statement))),

    // Binding counts parameters from 1, as SQLite does.
    Native("sqlite_bind_null", 2, (_, arguments) =>
    {
      raw.sqlite3_bind_null(StatementOf(arguments[0]).Statement, (int)arguments[1].AsInt);
      return Value.None;
    }),

    Native("sqlite_bind_int", 3, (_, arguments) =>
    {
      raw.sqlite3_bind_int64(StatementOf(arguments[0]).Statement, (int)arguments[1].AsInt, arguments[2].AsInt);
      return Value.None;
    }),

    Native("sqlite_bind_float", 3, (_, arguments) =>
    {
      raw.sqlite3_bind_double(StatementOf(arguments[0]).Statement, (int)arguments[1].AsInt, arguments[2].AsFloat);
      return Value.None;
    }),

    Native("sqlite_bind_text", 3, (_, arguments) =>
    {
      raw.sqlite3_bind_text(StatementOf(arguments[0]).Statement, (int)arguments[1].AsInt, arguments[2].AsString);
      return Value.None;
    }),

    Native("sqlite_bind_bytes", 3, (_, arguments) =>
    {
      raw.sqlite3_bind_blob(StatementOf(arguments[0]).Statement, (int)arguments[1].AsInt, arguments[2].AsBytes);
      return Value.None;
    }),

    // True when there is a row to read, false once the statement is done.
    Native("sqlite_step", 1, (_, arguments) =>
    {
      var (connection, statement) = StatementOf(arguments[0]);
      var code = raw.sqlite3_step(statement);
      return code switch
      {
        raw.SQLITE_ROW => Results.Ok(Value.Bool(true)),
        raw.SQLITE_DONE => Results.Ok(Value.Bool(false)),
        _ => Failure(connection, code),
      };
    }),

    Native("sqlite_column_count", 1, (_, arguments) =>
      Value.Int(raw.sqlite3_column_count(StatementOf(arguments[0]).Statement))),

    // Columns count from 0, as SQLite does.
    Native("sqlite_column_name", 2, (_, arguments) =>
      Value.String(raw.sqlite3_column_name(StatementOf(arguments[0]).Statement, (int)arguments[1].AsInt)
        .utf8_to_string() ?? "")),

    // SQLite's kinds: 1 an int, 2 a float, 3 text, 4 bytes, 5 null.
    Native("sqlite_column_kind", 2, (_, arguments) =>
      Value.Int(raw.sqlite3_column_type(StatementOf(arguments[0]).Statement, (int)arguments[1].AsInt))),

    Native("sqlite_column_int", 2, (_, arguments) =>
      Value.Int(raw.sqlite3_column_int64(StatementOf(arguments[0]).Statement, (int)arguments[1].AsInt))),

    Native("sqlite_column_float", 2, (_, arguments) =>
      Value.Float(raw.sqlite3_column_double(StatementOf(arguments[0]).Statement, (int)arguments[1].AsInt))),

    Native("sqlite_column_text", 2, (_, arguments) =>
      Value.String(raw.sqlite3_column_text(StatementOf(arguments[0]).Statement, (int)arguments[1].AsInt)
        .utf8_to_string() ?? "")),

    Native("sqlite_column_bytes", 2, (_, arguments) =>
      Value.Bytes(raw.sqlite3_column_blob(StatementOf(arguments[0]).Statement, (int)arguments[1].AsInt).ToArray())),

    Native("sqlite_finalize", 1, (_, arguments) =>
    {
      if (Statements.TryRemove(arguments[0].AsInt, out var statement))
      {
        statement.Statement.Close();
      }

      return Value.None;
    }),

    // Rows the last insert, update or delete changed, and the last row
    // inserted's id.
    Native("sqlite_changes", 1, (_, arguments) => Value.Int(raw.sqlite3_changes(ConnectionOf(arguments[0])))),

    Native("sqlite_last_id", 1, (_, arguments) =>
      Value.Int(raw.sqlite3_last_insert_rowid(ConnectionOf(arguments[0])))),
  ];

  private static sqlite3 ConnectionOf(Value id) =>
    Connections.TryGetValue(id.AsInt, out var connection)
      ? connection
      : throw new RuntimeError("this database is closed");

  private static (sqlite3 Connection, sqlite3_stmt Statement) StatementOf(Value id) =>
    Statements.TryGetValue(id.AsInt, out var statement)
      ? statement
      : throw new RuntimeError("this statement is finished");

  private static string Message(sqlite3 connection) => raw.sqlite3_errmsg(connection).utf8_to_string() ?? "";

  // The kind of a failure from its code, and SQLite's message for it.
  private static Value Failure(sqlite3 connection, int code, bool prepare = false) =>
    Files.Failure((code & 0xff) switch
    {
      raw.SQLITE_CONSTRAINT => "constraint",
      raw.SQLITE_BUSY or raw.SQLITE_LOCKED => "busy",
      raw.SQLITE_CANTOPEN => "cant_open",
      raw.SQLITE_ERROR when prepare => "invalid",
      _ => "other",
    }, Message(connection));

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation) =>
    new(name, arity, implementation, Modules.System);
}
