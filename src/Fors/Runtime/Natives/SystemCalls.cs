using System.Diagnostics;

namespace Fors.Runtime.Natives;

// std.system: the operating system's primitives, which only the standard
// library may use; the friendly APIs (std.time, std.io, std.env) are written
// in Fors on top of them. Each is a few lines over .NET here, and would be
// one function of a native back end's runtime.
internal static class SystemCalls
{
  private const string Module = Modules.System;

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    Native("clock_nanoseconds", 0, (_, _) =>
    {
      ComptimeInputs.ReadsTheClock();
      return Value.Int((DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100);
    }),

    // Never goes back, unlike the clock, which can be set: for measuring.
    Native("monotonic_nanoseconds", 0, (_, _) =>
    {
      ComptimeInputs.ReadsTheClock();
      return Value.Int((long)((Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency));
    }),

    Native("utc_offset_seconds", 0, (_, _) =>
    {
      ComptimeInputs.ReadsTheClock();
      return Value.Int((long)TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow).TotalSeconds);
    }),

    // The value `make` gives, made the first time the program asks for the
    // key and kept for every time after (only one task runs at a time).
    Native("once", 2, (context, arguments) =>
    {
      var key = arguments[0].AsString;
      if (!context.Once.TryGetValue(key, out var value))
      {
        value = context.Run(arguments[1]);
        context.Once[key] = value;
      }

      return value;
    }),

    Native("tz_embedded", 1, (_, arguments) =>
      TimeZoneData.Zone(arguments[0].AsString) is { } data ? Value.Bytes(data) : Value.None),

    Native("tz_embedded_names", 0, (_, _) => Value.List([.. TimeZoneData.Names.Select(Value.String)])),

    Native("tz_embedded_version", 0, (_, _) => Value.String(TimeZoneData.Version)),

    Native("tz_host_zone", 0, (_, _) =>
    {
      ComptimeInputs.ReadsTheClock();
      return TimeZoneData.HostZone() is { } name ? Value.String(name) : Value.None;
    }),

    Native("link_target", 1, (_, arguments) =>
    {
      var path = arguments[0].AsString;
      ComptimeInputs.Record("link", path);
      try
      {
        return new FileInfo(path).LinkTarget is { } target ? Value.String(target) : Value.None;
      }
      catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
      {
        return Value.None;
      }
    }),

    // A waiting point: other tasks run meanwhile, and a cancelled task
    // stops here. A wait longer than a timer takes (about 24.8 days) is
    // several, and one under a millisecond is rounded up to one.
    Native("sleep_nanoseconds", 1, (context, arguments) =>
    {
      var nanoseconds = arguments[0].AsInt;
      if (nanoseconds < 0)
      {
        throw new RuntimeError($"can't sleep a negative time, {nanoseconds} nanoseconds");
      }

      var milliseconds = nanoseconds / 1_000_000 + (nanoseconds % 1_000_000 > 0 ? 1 : 0);
      while (milliseconds > 0)
      {
        var now = Math.Min(milliseconds, int.MaxValue - 1);
        if (context.TasksIfAny is { } tasks)
        {
          tasks.Sleep(now * 1_000_000);
        }
        else
        {
          Thread.Sleep((int)now);
        }

        milliseconds -= now;
      }

      return Value.None;
    }),

    // The real environment first, then what `fors run` adds (.env files and
    // fors.project's run_env).
    Native("environment", 1, (context, arguments) =>
    {
      var name = arguments[0].AsString;
      ComptimeInputs.Record("env", name);
      return (Environment.GetEnvironmentVariable(name) ?? context.Environment?.GetValueOrDefault(name)) is { } value
        ? Value.String(value)
        : Value.None;
    }),

    Native("arguments", 0, (context, _) =>
      Value.List([.. (context.Arguments ?? []).Select(Value.String)])),

    // A line without its line break, or none at the end of the input. What
    // was written goes out first, so a prompt shows before the program waits.
    Native("read_line", 0, Outside((context, _) =>
    {
      context.Output.Flush();
      return context.Input?.ReadLine() is { } line ? Value.String(line) : Value.None;
    })),

    // All of the program's input that is left, as one text.
    Native("read_all", 0, Outside((context, _) =>
    {
      context.Output.Flush();
      return Value.String(context.Input?.ReadToEnd() ?? "");
    })),

    // Writes the text to the error output (stderr), where dbg writes.
    Native("write_error", 1, (context, arguments) =>
    {
      context.Output.Flush();
      context.Debug.Write(arguments[0].AsString);
      return Value.None;
    }),

    // Runs the function; a runtime error inside it is the Result's error,
    // (message, file, line, column), instead of ending the program.
    Native("recover", 1, (context, arguments) =>
    {
      var recovered = context.Recover(arguments[0]);
      return recovered.Message is null
        ? Results.Ok(recovered.Value)
        : Results.Err(Value.Tuple([
          Value.String(recovered.Message), Value.String(recovered.File), Value.Int(recovered.Line),
          Value.Int(recovered.Column),
        ]));
    }),

    // Fails with the message at the place given, as recover gave it: the
    // main file as its path was given ("" for none), a module's in full.
    Native("resume", 4, (context, arguments) =>
    {
      var file = arguments[1].AsString;
      var line = (int)arguments[2].AsInt;
      var column = (int)arguments[3].AsInt;
      var at = new Position(0, line, column)
      {
        File = file == "" || file == context.SourcePath ? null : file,
      };
      throw new RuntimeError(arguments[0].AsString) { At = new Span(at, at) };
    }),

    // Files and folders: each gives a Result whose error is (kind, message),
    // the kind one of not_found, not_allowed, is_a_directory,
    // not_a_directory, already_exists or other, which std.io.files turns
    // into a FileError. Text is UTF-8: a byte order mark is skipped when
    // reading and none is written.
    Native("read_text", 1, (_, arguments) =>
    {
      var path = arguments[0].AsString;
      ComptimeInputs.Record("file", path);
      return Files.Attempt(path, () => Directory.Exists(path)
        ? Files.Failure("is_a_directory", path)
        : Results.Ok(Value.String(File.ReadAllText(path))));
    }),

    Native("write_text", 3, (_, arguments) =>
    {
      var path = arguments[0].AsString;
      var text = arguments[1].AsString;
      var append = arguments[2].AsBool;
      return Files.Attempt(path, () =>
      {
        if (Directory.Exists(path))
        {
          return Files.Failure("is_a_directory", path);
        }

        if (append)
        {
          File.AppendAllText(path, text, Files.Utf8);
        }
        else
        {
          File.WriteAllText(path, text, Files.Utf8);
        }

        return Results.Ok(Value.None);
      });
    }),

    Native("read_bytes", 1, (_, arguments) =>
    {
      var path = arguments[0].AsString;
      ComptimeInputs.Record("file", path);
      return Files.Attempt(path, () => Directory.Exists(path)
        ? Files.Failure("is_a_directory", path)
        : Results.Ok(Value.Bytes(File.ReadAllBytes(path))));
    }),

    Native("write_bytes", 3, (_, arguments) =>
    {
      var path = arguments[0].AsString;
      var data = arguments[1].AsBytes.ToArray();
      var append = arguments[2].AsBool;
      return Files.Attempt(path, () =>
      {
        if (Directory.Exists(path))
        {
          return Files.Failure("is_a_directory", path);
        }

        using var stream = new FileStream(path, append ? FileMode.Append : FileMode.Create, FileAccess.Write);
        stream.Write(data);
        return Results.Ok(Value.None);
      });
    }),

    // The lines of a block of the file from a byte position: about 64 KB, cut
    // after its last line break (a byte no UTF-8 character holds, so no
    // character or \r\n is split), and where the next block starts, -1 at the
    // end. The file is opened and closed each time, so no handle is kept.
    Native("read_lines_at", 2, (_, arguments) =>
    {
      var path = arguments[0].AsString;
      ComptimeInputs.Record("file", path);
      var offset = arguments[1].AsInt;
      return Files.Attempt(path, () => Directory.Exists(path)
        ? Files.Failure("is_a_directory", path)
        : Results.Ok(Files.ReadLinesAt(path, offset)));
    }),

    // "file", "directory", or "none" when nothing is there (or it can't be
    // looked at).
    Native("path_kind", 1, (_, arguments) =>
    {
      var path = arguments[0].AsString;
      ComptimeInputs.Record("kind", path);
      return Value.String(File.Exists(path) ? "file" : Directory.Exists(path) ? "directory" : "none");
    }),

    // The names of what a folder holds, in text order, so a program lists
    // them the same way every run.
    Native("list_directory", 1, (_, arguments) =>
    {
      var path = arguments[0].AsString;
      ComptimeInputs.Record("dir", path);
      return Files.Attempt(path, () =>
      {
        if (File.Exists(path))
        {
          return Files.Failure("not_a_directory", path);
        }

        var names = Directory.EnumerateFileSystemEntries(path).Select(entry => Path.GetFileName(entry)).ToList();
        names.Sort(TextOrder.Compare);
        return Results.Ok(Value.List([.. names.Select(Value.String)]));
      });
    }),

    // A folder, and the folders above it that aren't there yet.
    Native("create_directory", 1, (_, arguments) =>
    {
      var path = arguments[0].AsString;
      return Files.Attempt(path, () =>
      {
        if (File.Exists(path))
        {
          return Files.Failure("already_exists", path);
        }

        Directory.CreateDirectory(path);
        return Results.Ok(Value.None);
      });
    }),

    // A file, or a folder that is empty.
    Native("remove_path", 1, (_, arguments) =>
    {
      var path = arguments[0].AsString;
      return Files.Attempt(path, () =>
      {
        if (File.Exists(path))
        {
          File.Delete(path);
        }
        else if (Directory.Exists(path))
        {
          if (Directory.EnumerateFileSystemEntries(path).Any())
          {
            return Files.Failure("other", "the folder isn't empty");
          }

          Directory.Delete(path);
        }
        else
        {
          return Files.Failure("not_found", path);
        }

        return Results.Ok(Value.None);
      });
    }),

    // A file or folder moved or renamed; nothing already at the new path is
    // replaced.
    Native("move_path", 2, (_, arguments) =>
    {
      var from = arguments[0].AsString;
      var to = arguments[1].AsString;
      return Files.Attempt(from, () =>
      {
        if (File.Exists(to) || Directory.Exists(to))
        {
          return Files.Failure("already_exists", to);
        }

        if (File.Exists(from))
        {
          File.Move(from, to);
        }
        else if (Directory.Exists(from))
        {
          Directory.Move(from, to);
        }
        else
        {
          return Files.Failure("not_found", from);
        }

        return Results.Ok(Value.None);
      });
    }),

    // A file copied; nothing already at the new path is replaced.
    Native("copy_file", 2, (_, arguments) =>
    {
      var from = arguments[0].AsString;
      var to = arguments[1].AsString;
      return Files.Attempt(from, () =>
      {
        if (Directory.Exists(from))
        {
          return Files.Failure("is_a_directory", from);
        }

        if (File.Exists(to) || Directory.Exists(to))
        {
          return Files.Failure("already_exists", to);
        }

        File.Copy(from, to);
        return Results.Ok(Value.None);
      });
    }),

    // Stops the program with a runtime error, for errors raised from Fors.
    Native("fail", 1, (_, arguments) => throw new RuntimeError(arguments[0].AsString)),

    // An item the standard library knows is there: unlike get, it gives the
    // item itself rather than an optional, which is ambiguous when the items
    // are optional themselves.
    Native("item", 2, (_, arguments) =>
    {
      var list = arguments[0].AsList;
      var index = arguments[1].AsInt;
      return index >= 0 && index < list.Length
        ? list[(int)index]
        : throw new RuntimeError($"index {index} is out of range for a list of {list.Length} items");
    }),

    // A list with an item put in, replaced or taken out at an index, which
    // the caller knows fits. Natively, a list nothing else holds is changed
    // in place; here, as for every list, a new one is made.
    Native("list_insert", 3, (_, arguments) =>
    {
      var list = arguments[0].AsList;
      var index = InsertIndex(list.Length, arguments[1].AsInt);
      return Value.List([.. list[..index], arguments[2], .. list[index..]]);
    }),
    Native("list_replace", 3, (_, arguments) =>
    {
      var list = arguments[0].AsList;
      var index = ItemIndex(list.Length, arguments[1].AsInt);
      return Value.List([.. list[..index], arguments[2], .. list[(index + 1)..]]);
    }),
    Native("list_remove_at", 2, (_, arguments) =>
    {
      var list = arguments[0].AsList;
      var index = ItemIndex(list.Length, arguments[1].AsInt);
      return Value.List([.. list[..index], .. list[(index + 1)..]]);
    }),

    // sort's order, for the standard library's functions that order by a key.
    Native("compare", 2, (_, arguments) => Value.Int(Math.Sign(Lists.Compare(arguments[0], arguments[1])))),

    // the order map keys and set items are kept in.
    Native("key_compare", 2,
      (_, arguments) => Value.Int(Math.Sign(MapKeyComparer.Instance.Compare(arguments[0], arguments[1])))),

    // std.seqs' stages, as loops in C# that call the sequence's pull and the
    // functions they are given.
    Native("seq_empty", 0, (_, _) => SeqStages.Empty()),
    Native("seq_from", 1, (_, arguments) => SeqStages.From(arguments[0])),
    Native("seq_count_from", 1, (_, arguments) => SeqStages.CountFrom(arguments[0].AsInt)),
    Native("seq_repeat", 1, (_, arguments) => SeqStages.Repeat(arguments[0])),
    Native("seq_iterate", 2, (_, arguments) => SeqStages.Iterate(arguments[0], arguments[1])),
    Native("seq_unfold", 2, (_, arguments) => SeqStages.Unfold(arguments[0], arguments[1])),
    Native("seq_concat", 2, (_, arguments) => SeqStages.Concat(arguments[0], arguments[1])),
    Native("seq_map", 2, (_, arguments) => SeqStages.Map(arguments[0], arguments[1])),
    Native("seq_filter", 2, (_, arguments) => SeqStages.Filter(arguments[0], arguments[1])),
    Native("seq_take", 2, (_, arguments) => SeqStages.Take(arguments[0], arguments[1].AsInt)),
    Native("seq_take_while", 2, (_, arguments) => SeqStages.TakeWhile(arguments[0], arguments[1])),
    Native("seq_drop", 2, (_, arguments) => SeqStages.Drop(arguments[0], arguments[1].AsInt)),
    Native("seq_drop_while", 2, (_, arguments) => SeqStages.DropWhile(arguments[0], arguments[1])),
    Native("seq_enumerate", 1, (_, arguments) => SeqStages.Enumerate(arguments[0], 0)),
    Native("seq_zip", 2, (_, arguments) => SeqStages.Zip(arguments[0], arguments[1])),
    Native("seq_flat_map", 2, (_, arguments) => SeqStages.FlatMap(arguments[0], arguments[1])),
    Native("seq_chunks", 2, (_, arguments) => SeqStages.Chunks(arguments[0], arguments[1].AsInt)),
    Native("seq_windows", 2, (_, arguments) => SeqStages.Windows(arguments[0], arguments[1].AsInt)),
    Native("seq_scan", 3, (_, arguments) => SeqStages.Scan(arguments[0], arguments[1], arguments[2])),
    Native("seq_to_list", 1, (context, arguments) => SeqStages.ToList(context, arguments[0])),

    // TCP, for std.http
    .. Sockets.Functions,
    .. Sqlite.Functions,
    .. Crypto.Functions,

    // Tasks, scopes and channels, for std.tasks (see TaskRuntime)
    Native("task_scope", 1, (context, arguments) => context.Tasks.Scope(arguments[0])),
    Native("task_spawn", 2, (context, arguments) => context.Tasks.Spawn(arguments[0], arguments[1], context.Call)),
    Native("task_wait", 1, (context, arguments) => context.Tasks.Wait(arguments[0])),
    Native("task_wait_for", 2, (context, arguments) =>
      Value.Bool(context.Tasks.WaitFor(arguments[0], arguments[1].AsInt))),
    Native("task_cancel", 1, (_, arguments) =>
    {
      TaskRuntime.Cancel(arguments[0]);
      return Value.None;
    }),
    Native("channel_new", 1, (_, arguments) => TaskRuntime.NewChannel(arguments[0].AsInt)),
    Native("channel_send", 2, (context, arguments) =>
    {
      context.Tasks.Send(arguments[0], arguments[1]);
      return Value.None;
    }),
    Native("channel_receive", 1, (context, arguments) => context.Tasks.Receive(arguments[0])),
    Native("channel_try_receive", 1, (context, arguments) => context.Tasks.TryReceive(arguments[0])),
    Native("channel_wait_any", 2, (context, arguments) =>
    {
      context.Tasks.WaitAny(arguments[0], arguments[1].AsInt);
      return Value.None;
    }),
    Native("channel_close", 1, (context, arguments) =>
    {
      context.Tasks.Close(arguments[0]);
      return Value.None;
    }),
  ];

  // A native that blocks outside the program (reading the console or a
  // socket): it runs without the turn, so other tasks go on meanwhile.
  internal static NativeBody Outside(NativeBody body) => (context, arguments) =>
  {
    if (context.TasksIfAny is not { } tasks)
    {
      return body(context, arguments);
    }

    var copied = arguments.ToArray();
    return tasks.Outside(() => body(context, copied));
  };

  // An index a list's item can go in before (up to its length), or one of
  // its items.
  private static int InsertIndex(int length, long index) =>
    index >= 0 && index <= length
      ? (int)index
      : throw new RuntimeError($"can't insert at {index} in a list of {length} items");

  private static int ItemIndex(int length, long index) =>
    index >= 0 && index < length
      ? (int)index
      : throw new RuntimeError($"index {index} is out of range for a list of {length} items");

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation) =>
    new(name, arity, implementation, Module);
}

// What the file natives share: turning .NET's exceptions into a Result's
// error of (kind, message), as std.io.files reads it.
internal static class Files
{
  public static readonly System.Text.UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

  private const int BlockSize = 64 * 1024;

  // (lines, next position) for read_lines_at; lines split as strings.lines
  // splits them.
  public static Value ReadLinesAt(string path, long offset)
  {
    using var stream = File.OpenRead(path);
    if (offset < 0 || offset >= stream.Length)
    {
      return Value.Tuple([Value.List([]), Value.Int(-1)]);
    }

    stream.Position = offset;
    var bytes = new List<byte>();
    var chunk = new byte[BlockSize];
    var cut = -1;
    var atEnd = false;
    while (cut < 0)
    {
      var read = stream.Read(chunk, 0, chunk.Length);
      if (read == 0)
      {
        atEnd = true;
        break;
      }

      var lastBreak = Array.LastIndexOf(chunk, (byte)'\n', read - 1);
      if (lastBreak >= 0)
      {
        cut = bytes.Count + lastBreak + 1;
      }

      bytes.AddRange(chunk.AsSpan(0, read));
    }

    var length = atEnd ? bytes.Count : cut;
    var block = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(bytes)[..length];
    var start = offset == 0 && block.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? 3 : 0;
    using var reader = new StringReader(Utf8.GetString(block[start..]));
    var lines = new List<Value>();
    while (reader.ReadLine() is { } line)
    {
      lines.Add(Value.String(line));
    }

    var next = offset + length;
    return Value.Tuple([Value.List([.. lines]), Value.Int(atEnd || next >= stream.Length ? -1 : next)]);
  }

  public static Value Failure(string kind, string message) =>
    Results.Err(Value.Tuple([Value.String(kind), Value.String(message)]));

  public static Value Attempt(string path, Func<Value> action)
  {
    try
    {
      return action();
    }
    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
    {
      return Failure("not_found", path);
    }
    catch (UnauthorizedAccessException)
    {
      return Failure("not_allowed", path);
    }
    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
    {
      return Failure("other", "it isn't a path");
    }
    catch (IOException ex)
    {
      return Failure(File.Exists(path) || Directory.Exists(path) ? "other" : "not_found", ex.Message);
    }
  }
}
