using Fors.Checking;
using Fors.Syntax;

namespace Fors.Llvm;

// std.system's operating system primitives (runtime/src/system.rs), which
// std.io.files, std.io.console, std.env and std.time are written in Fors on
// top of, and std.project.path. A primitive that can fail gives its error
// through two out pointers, the kind and the detail, made into the
// Result's Err((kind, detail)) here.
internal sealed partial class LlvmEmitter
{
  private const string SystemHeader = """
    declare void @fors_set_arguments(i32, ptr)
    declare ptr @fors_sys_read_text(ptr, ptr, ptr)
    declare ptr @fors_list_insert_owned(ptr, i64, ptr, ptr)
    declare ptr @fors_list_replace_owned(ptr, i64, ptr, ptr)
    declare ptr @fors_list_remove_owned(ptr, i64, ptr)
    declare ptr @fors_list_sort_owned(ptr, ptr)
    declare i64 @fors_list_search(ptr, ptr, ptr)
    declare ptr @fors_sys_read_lines_at(ptr, i64, ptr, ptr, ptr, ptr)
    declare void @fors_sys_write_text(ptr, ptr, i1 zeroext, ptr, ptr)
    declare ptr @fors_sys_path_kind(ptr)
    declare ptr @fors_sys_list_directory(ptr, ptr, ptr, ptr)
    declare void @fors_sys_change(i64, ptr, ptr, ptr, ptr)
    declare ptr @fors_sys_environment(ptr)
    declare ptr @fors_sys_arguments(ptr)
    declare ptr @fors_sys_read_line()
    declare ptr @fors_sys_read_all()
    declare void @fors_sys_write_error(ptr)
    declare i64 @fors_sys_clock(i64)
    declare i64 @fors_sys_utc_offset()
    declare ptr @fors_sys_tz_embedded(ptr)
    declare ptr @fors_sys_tz_embedded_names(ptr)
    declare ptr @fors_sys_tz_embedded_version()
    declare ptr @fors_sys_tz_host_zone()
    declare ptr @fors_sys_link_target(ptr)
    declare void @fors_sys_sleep(i64)
    declare ptr @fors_project_path(ptr, ptr)
    declare i64 @fors_sys_tcp_listen(ptr, i64, ptr, ptr)
    declare i64 @fors_sys_tcp_port(i64)
    declare ptr @fors_sys_tcp_peer(i64)
    declare i64 @fors_sys_tcp_accept(i64, ptr, ptr)
    declare i64 @fors_sys_connect(ptr, i64, i1 zeroext, ptr, ptr)
    declare ptr @fors_sys_tcp_read_all(i64, ptr, ptr)
    declare ptr @fors_sys_tcp_read_until(i64, ptr, i64, ptr, ptr)
    declare ptr @fors_sys_tcp_read_exact(i64, i64, ptr, ptr)
    declare void @fors_sys_tcp_write(i64, ptr, ptr, ptr)
    declare void @fors_sys_tcp_close(i64)
    declare void @fors_sys_tcp_set_timeout(i64, i64)
    declare i1 @fors_sys_tcp_pending(i64)
    declare i1 @fors_sys_stopping()
    declare void @fors_sys_tcp_park(i64, ptr)
    declare i64 @fors_sys_tcp_unpark(ptr)
    declare ptr @fors_sys_percent_decode(ptr)
    declare ptr @fors_sys_crypto_sha256(ptr)
    declare ptr @fors_sys_crypto_sha512(ptr)
    declare ptr @fors_sys_crypto_hmac(ptr, ptr, i1 zeroext)
    declare ptr @fors_sys_crypto_random_bytes(i64)
    declare zeroext i1 @fors_sys_crypto_equal(ptr, ptr)
    declare ptr @fors_sys_crypto_pbkdf2_sha256(ptr, ptr, i64, i64)
    declare ptr @fors_sys_crypto_argon2id(ptr, ptr, i64, i64, i64, i64)
    declare ptr @fors_sys_crypto_generate(ptr)
    declare ptr @fors_sys_crypto_sign(ptr, ptr, ptr, ptr)
    declare zeroext i1 @fors_sys_crypto_verify(ptr, ptr, ptr, ptr, ptr)
    declare i64 @fors_sys_sqlite_open(ptr, ptr, ptr)
    declare void @fors_sys_sqlite_close(i64)
    declare void @fors_sys_sqlite_exec(i64, ptr, ptr, ptr)
    declare i64 @fors_sys_sqlite_prepare(i64, ptr, ptr, ptr)
    declare i64 @fors_sys_sqlite_parameter_count(i64)
    declare void @fors_sys_sqlite_bind_null(i64, i64)
    declare void @fors_sys_sqlite_bind_int(i64, i64, i64)
    declare void @fors_sys_sqlite_bind_float(i64, i64, double)
    declare void @fors_sys_sqlite_bind_bytes(i64, i64, ptr, i1 zeroext)
    declare zeroext i1 @fors_sys_sqlite_step(i64, ptr, ptr)
    declare i64 @fors_sys_sqlite_column_count(i64)
    declare ptr @fors_sys_sqlite_column_name(i64, i64)
    declare i64 @fors_sys_sqlite_column_kind(i64, i64)
    declare i64 @fors_sys_sqlite_column_int(i64, i64)
    declare double @fors_sys_sqlite_column_float(i64, i64)
    declare ptr @fors_sys_sqlite_column_bytes(i64, i64, i1 zeroext)
    declare void @fors_sys_sqlite_finalize(i64)
    declare i64 @fors_sys_sqlite_changes(i64)
    declare i64 @fors_sys_sqlite_last_id(i64)

    """;

  // std.system.once: a global per key holding the value, made constant
  // (frozen) so every task may read it, and its state (0 not made, 1 being
  // made, 2 made). Two tasks making it at once each get their own; the first
  // to finish keeps it for everyone after.
  private V EmitOnce(V make, TypeSymbol? resultType, CallExpression e)
  {
    if (e.Arguments.FirstOrDefault() is not StringLiteralExpression key || resultType is null
        || make.Type is not FunctionTypeSymbol type)
    {
      return Unsupported("a once without a literal key", e.Span);
    }

    if (!_onceGlobals.TryGetValue(key.Value, out var global))
    {
      global = $"@once.{Token($"once {key.Value}")}";
      _onceGlobals[key.Value] = global;
      _globalDefinitions.Append($"{global} = internal global {Ir(resultType)} {Zero(resultType)}\n");
      _globalDefinitions.Append($"{global}.state = internal global i32 0\n");
    }

    var state = Temp();
    Emit($"{state} = load atomic i32, ptr {global}.state acquire, align 4");
    var made = Temp();
    Emit($"{made} = icmp eq i32 {state}, 2");
    return Branch(made, resultType, () =>
    {
      var kept = Temp();
      Emit($"{kept} = load {Ir(resultType)}, ptr {global}");
      var value = new V(kept, resultType);
      Retain(value);
      return value;
    }, () =>
    {
      var value = CallCode(code: null, make, type, [], e, releaseBlock: true);
      if (IsDead(value))
      {
        return value;
      }

      var exchanged = Temp();
      Emit($"{exchanged} = cmpxchg ptr {global}.state, i32 0, i32 1 acq_rel acquire");
      var won = Temp();
      Emit($"{won} = extractvalue {{ i32, i1 }} {exchanged}, 1");
      return Branch(won, resultType, () =>
      {
        var frozen = Share(value, "true");
        Emit($"store {Ir(resultType)} {frozen.Ir}, ptr {global}");
        Emit($"store atomic i32 2, ptr {global}.state release, align 4");
        return frozen;
      }, () => value, e.Span);
    }, e.Span);
  }

  // After a primitive that waits on a socket, where a cancelled task
  // stops: its Result is released when the flag is set.
  private V Waited(V result)
  {
    CheckFailing(IsCounted(result.Type) ? [result] : []);
    return result;
  }

  private V? EmitSystemBuiltin(string name, List<V> arguments, CallExpression e, TypeSymbol? resultType)
  {
    var span = e.Span;
    var texts = new ListTypeSymbol(TypeSymbol.String);
    switch (name, arguments)
    {
      case ("std.system.recover", [var work]):
        return EmitRecover(work, resultType, e);
      case ("std.system.once", [_, var make]):
        return EmitOnce(make, resultType, e);
      // TCP, for std.http (runtime/src/net.rs)
      case ("std.system.tcp_listen", [var host, var port]):
        return Fallible(resultType, span, [host], (kind, detail) =>
        {
          var id = Temp();
          Emit($"{id} = call i64 @fors_sys_tcp_listen(ptr {host.Ir}, i64 {port.Ir}, ptr {kind}, ptr {detail})");
          return new V(id, TypeSymbol.Int);
        });
      case ("std.system.tcp_port", [var listener]):
      {
        var port = Temp();
        Emit($"{port} = call i64 @fors_sys_tcp_port(i64 {listener.Ir})");
        return new V(port, TypeSymbol.Int);
      }
      case ("std.system.tcp_peer", [var connection]):
      {
        var peer = Temp();
        Emit($"{peer} = call ptr @fors_sys_tcp_peer(i64 {connection.Ir})");
        return new V(peer, TypeSymbol.String);
      }
      case ("std.system.tcp_accept", [var listener]):
        return Waited(Fallible(resultType, span, [], (kind, detail) =>
        {
          var id = Temp();
          Emit($"{id} = call i64 @fors_sys_tcp_accept(i64 {listener.Ir}, ptr {kind}, ptr {detail})");
          return new V(id, TypeSymbol.Int);
        }));
      case ("std.system.tcp_connect" or "std.system.tls_connect", [var host, var port]):
        return Waited(Fallible(resultType, span, [host], (kind, detail) =>
        {
          var id = Temp();
          Emit($"{id} = call i64 @fors_sys_connect(ptr {host.Ir}, i64 {port.Ir}, " +
               $"i1 zeroext {(name == "std.system.tls_connect" ? "true" : "false")}, ptr {kind}, ptr {detail})");
          return new V(id, TypeSymbol.Int);
        }));
      case ("std.system.tcp_read_all", [var connection]):
        return Waited(Fallible(resultType, span, [], (kind, detail) =>
        {
          var read = Temp();
          Emit($"{read} = call ptr @fors_sys_tcp_read_all(i64 {connection.Ir}, ptr {kind}, ptr {detail})");
          return new V(read, TypeSymbol.Bytes);
        }));
      case ("std.system.tcp_read_until", [var connection, var delimiter, var limit]):
        return Waited(Fallible(resultType, span, [delimiter], (kind, detail) =>
        {
          var read = Temp();
          Emit($"{read} = call ptr @fors_sys_tcp_read_until(i64 {connection.Ir}, ptr {delimiter.Ir}, " +
               $"i64 {limit.Ir}, ptr {kind}, ptr {detail})");
          return new V(read, TypeSymbol.Optional(TypeSymbol.String));
        }));
      case ("std.system.tcp_read_exact", [var connection, var count]):
        return Waited(Fallible(resultType, span, [], (kind, detail) =>
        {
          var read = Temp();
          Emit($"{read} = call ptr @fors_sys_tcp_read_exact(i64 {connection.Ir}, i64 {count.Ir}, ptr {kind}, " +
               $"ptr {detail})");
          return new V(read, TypeSymbol.Optional(TypeSymbol.Bytes));
        }));
      case ("std.system.tcp_write", [var connection, var content]):
        return Waited(Fallible(resultType, span, [content], (kind, detail) =>
        {
          Emit($"call void @fors_sys_tcp_write(i64 {connection.Ir}, ptr {content.Ir}, ptr {kind}, ptr {detail})");
          return V.None;
        }));
      case ("std.system.tcp_close", [var connection]):
        Emit($"call void @fors_sys_tcp_close(i64 {connection.Ir})");
        return V.None;
      case ("std.system.tcp_pending", [var connection]):
      {
        var pending = Temp();
        Emit($"{pending} = call i1 @fors_sys_tcp_pending(i64 {connection.Ir})");
        return new V(pending, TypeSymbol.Bool);
      }
      case ("std.system.stopping", []):
      {
        // WebAssembly has no signals, so it never stops this way
        if (Wasm)
        {
          return new V("false", TypeSymbol.Bool);
        }

        var stopping = Temp();
        Emit($"{stopping} = call i1 @fors_sys_stopping()");
        return new V(stopping, TypeSymbol.Bool);
      }
      case ("std.system.tcp_set_timeout", [var connection, var milliseconds]):
        Emit($"call void @fors_sys_tcp_set_timeout(i64 {connection.Ir}, i64 {milliseconds.Ir})");
        return V.None;
      case ("std.system.tcp_park", [var connection, var key]):
        Emit($"call void @fors_sys_tcp_park(i64 {connection.Ir}, ptr {key.Ir})");
        Release(key);
        return V.None;
      case ("std.system.tcp_unpark", [var key]):
      {
        var id = Temp();
        Emit($"{id} = call i64 @fors_sys_tcp_unpark(ptr {key.Ir})");
        Release(key);
        var found = Temp();
        Emit($"{found} = icmp sgt i64 {id}, 0");
        var type = (OptionalTypeSymbol)TypeSymbol.Optional(TypeSymbol.Int);
        return Branch(found, type, () => new V(id, TypeSymbol.Int), () => new V(Zero(type), type), span);
      }
      case ("std.system.percent_decode", [var content]):
      {
        var decoded = Temp();
        Emit($"{decoded} = call ptr @fors_sys_percent_decode(ptr {content.Ir})");
        Release(content);
        return new V(decoded, TypeSymbol.Optional(TypeSymbol.String));
      }
      // Cryptography, for std.crypto (runtime/src/crypto.rs)
      case ("std.system.crypto_sha256" or "std.system.crypto_sha512", [var data]):
      {
        var digest = Temp();
        Emit($"{digest} = call ptr @fors_sys_{name["std.system.".Length..]}(ptr {data.Ir})");
        Release(data);
        return new V(digest, TypeSymbol.Bytes);
      }
      case ("std.system.crypto_hmac_sha256" or "std.system.crypto_hmac_sha512", [var data, var key]):
      {
        var signed = Temp();
        Emit($"{signed} = call ptr @fors_sys_crypto_hmac(ptr {data.Ir}, ptr {key.Ir}, " +
             $"i1 zeroext {(name.EndsWith("512", StringComparison.Ordinal) ? "true" : "false")})");
        Release(data);
        Release(key);
        return new V(signed, TypeSymbol.Bytes);
      }
      case ("std.system.crypto_random_bytes", [var count]):
      {
        var made = Temp();
        Emit($"{made} = call ptr @fors_sys_crypto_random_bytes(i64 {count.Ir})");
        return new V(made, TypeSymbol.Bytes);
      }
      case ("std.system.crypto_equal", [var left, var right]):
      {
        var same = Temp();
        Emit($"{same} = call zeroext i1 @fors_sys_crypto_equal(ptr {left.Ir}, ptr {right.Ir})");
        Release(left);
        Release(right);
        return new V(same, TypeSymbol.Bool);
      }
      case ("std.system.crypto_generate", [var algorithm]):
      {
        var pair = Temp();
        Emit($"{pair} = call ptr @fors_sys_crypto_generate(ptr {algorithm.Ir})");
        Release(algorithm);
        return new V(pair, TypeSymbol.Bytes);
      }
      case ("std.system.crypto_sign", [var algorithm, var secret, var publicKey, var data]):
      {
        var signature = Temp();
        Emit($"{signature} = call ptr @fors_sys_crypto_sign(ptr {algorithm.Ir}, ptr {secret.Ir}, " +
             $"ptr {publicKey.Ir}, ptr {data.Ir})");
        Release(algorithm);
        Release(secret);
        Release(publicKey);
        Release(data);
        return new V(signature, TypeSymbol.Bytes);
      }
      case ("std.system.crypto_verify", [var algorithm, var key, var exponent, var data, var signature]):
      {
        var valid = Temp();
        Emit($"{valid} = call zeroext i1 @fors_sys_crypto_verify(ptr {algorithm.Ir}, ptr {key.Ir}, " +
             $"ptr {exponent.Ir}, ptr {data.Ir}, ptr {signature.Ir})");
        Release(algorithm);
        Release(key);
        Release(exponent);
        Release(data);
        Release(signature);
        return new V(valid, TypeSymbol.Bool);
      }
      case ("std.system.crypto_pbkdf2_sha256", [var password, var salt, var iterations, var length]):
      {
        var derived = Temp();
        Emit($"{derived} = call ptr @fors_sys_crypto_pbkdf2_sha256(ptr {password.Ir}, ptr {salt.Ir}, " +
             $"i64 {iterations.Ir}, i64 {length.Ir})");
        Release(password);
        Release(salt);
        return new V(derived, TypeSymbol.Bytes);
      }
      case ("std.system.crypto_argon2id", [var password, var salt, var memory, var iterations, var lanes, var length]):
      {
        var derived = Temp();
        Emit($"{derived} = call ptr @fors_sys_crypto_argon2id(ptr {password.Ir}, ptr {salt.Ir}, " +
             $"i64 {memory.Ir}, i64 {iterations.Ir}, i64 {lanes.Ir}, i64 {length.Ir})");
        Release(password);
        Release(salt);
        return new V(derived, TypeSymbol.Bytes);
      }
      // SQLite, for std.sqlite (runtime/src/sqlite.rs)
      case ("std.system.sqlite_open", [var path]):
        return Fallible(resultType, span, [path], (kind, detail) =>
        {
          var id = Temp();
          Emit($"{id} = call i64 @fors_sys_sqlite_open(ptr {path.Ir}, ptr {kind}, ptr {detail})");
          return new V(id, TypeSymbol.Int);
        });
      case ("std.system.sqlite_exec", [var database, var sql]):
        return Fallible(resultType, span, [sql], (kind, detail) =>
        {
          Emit($"call void @fors_sys_sqlite_exec(i64 {database.Ir}, ptr {sql.Ir}, ptr {kind}, ptr {detail})");
          return V.None;
        });
      case ("std.system.sqlite_prepare", [var database, var sql]):
        return Fallible(resultType, span, [sql], (kind, detail) =>
        {
          var id = Temp();
          Emit($"{id} = call i64 @fors_sys_sqlite_prepare(i64 {database.Ir}, ptr {sql.Ir}, ptr {kind}, ptr {detail})");
          return new V(id, TypeSymbol.Int);
        });
      case ("std.system.sqlite_step", [var statement]):
        return Fallible(resultType, span, [], (kind, detail) =>
        {
          var row = Temp();
          Emit($"{row} = call zeroext i1 @fors_sys_sqlite_step(i64 {statement.Ir}, ptr {kind}, ptr {detail})");
          return new V(row, TypeSymbol.Bool);
        });
      case ("std.system.sqlite_close" or "std.system.sqlite_finalize", [var id]):
        Emit($"call void @fors_sys_{name["std.system.".Length..]}(i64 {id.Ir})");
        return V.None;
      case ("std.system.sqlite_parameter_count" or "std.system.sqlite_column_count" or "std.system.sqlite_changes"
        or "std.system.sqlite_last_id", [var id]):
      {
        var count = Temp();
        Emit($"{count} = call i64 @fors_sys_{name["std.system.".Length..]}(i64 {id.Ir})");
        return new V(count, TypeSymbol.Int);
      }
      case ("std.system.sqlite_bind_null", [var statement, var at]):
        Emit($"call void @fors_sys_sqlite_bind_null(i64 {statement.Ir}, i64 {at.Ir})");
        return V.None;
      case ("std.system.sqlite_bind_int", [var statement, var at, var value]):
        Emit($"call void @fors_sys_sqlite_bind_int(i64 {statement.Ir}, i64 {at.Ir}, i64 {value.Ir})");
        return V.None;
      case ("std.system.sqlite_bind_float", [var statement, var at, var value]):
        Emit($"call void @fors_sys_sqlite_bind_float(i64 {statement.Ir}, i64 {at.Ir}, double {value.Ir})");
        return V.None;
      case ("std.system.sqlite_bind_text" or "std.system.sqlite_bind_bytes", [var statement, var at, var value]):
        Emit($"call void @fors_sys_sqlite_bind_bytes(i64 {statement.Ir}, i64 {at.Ir}, ptr {value.Ir}, " +
             $"i1 zeroext {(name == "std.system.sqlite_bind_text" ? "true" : "false")})");
        Release(value);
        return V.None;
      case ("std.system.sqlite_column_name", [var statement, var at]):
      {
        var text = Temp();
        Emit($"{text} = call ptr @fors_sys_sqlite_column_name(i64 {statement.Ir}, i64 {at.Ir})");
        return new V(text, TypeSymbol.String);
      }
      case ("std.system.sqlite_column_kind" or "std.system.sqlite_column_int", [var statement, var at]):
      {
        var value = Temp();
        Emit($"{value} = call i64 @fors_sys_{name["std.system.".Length..]}(i64 {statement.Ir}, i64 {at.Ir})");
        return new V(value, TypeSymbol.Int);
      }
      case ("std.system.sqlite_column_float", [var statement, var at]):
      {
        var value = Temp();
        Emit($"{value} = call double @fors_sys_sqlite_column_float(i64 {statement.Ir}, i64 {at.Ir})");
        return new V(value, TypeSymbol.Float);
      }
      case ("std.system.sqlite_column_text" or "std.system.sqlite_column_bytes", [var statement, var at]):
      {
        var value = Temp();
        var isText = name == "std.system.sqlite_column_text";
        Emit($"{value} = call ptr @fors_sys_sqlite_column_bytes(i64 {statement.Ir}, i64 {at.Ir}, " +
             $"i1 zeroext {(isText ? "true" : "false")})");
        return new V(value, isText ? TypeSymbol.String : TypeSymbol.Bytes);
      }
      // a list changed in place when nothing else holds it: the list and the
      // item are taken over, so neither is released here
      case ("std.system.list_insert" or "std.system.list_replace", [{ Type: ListTypeSymbol listType } list,
        var index, var item]):
      {
        var slot = Spill(Coerce(item, listType.Element, span));
        var changed = Temp();
        var function = name == "std.system.list_insert" ? "fors_list_insert_owned" : "fors_list_replace_owned";
        Emit($"{changed} = call ptr @{function}(ptr {list.Ir}, i64 {index.Ir}, ptr {slot}, " +
             $"ptr {Desc(listType.Element)})");
        return new V(changed, listType);
      }
      case ("std.system.list_remove_at", [{ Type: ListTypeSymbol listType } list, var index]):
      {
        var changed = Temp();
        Emit($"{changed} = call ptr @fors_list_remove_owned(ptr {list.Ir}, i64 {index.Ir}, " +
             $"ptr {Desc(listType.Element)})");
        return new V(changed, listType);
      }
      case ("std.system.read_text", [var path]):
        return Fallible(resultType, span, [path], (kind, detail) =>
        {
          var text = Temp();
          Emit($"{text} = call ptr @fors_sys_read_text(ptr {path.Ir}, ptr {kind}, ptr {detail})");
          return new V(text, TypeSymbol.String);
        });
      case ("std.system.read_lines_at", [var path, var offset]):
        return Fallible(resultType, span, [path], (kind, detail) =>
        {
          var next = Alloca("i64", "next");
          var lines = Temp();
          Emit($"{lines} = call ptr @fors_sys_read_lines_at(ptr {path.Ir}, i64 {offset.Ir}, " +
               $"ptr {Desc(TypeSymbol.String)}, ptr {next}, ptr {kind}, ptr {detail})");
          var after = Temp();
          Emit($"{after} = load i64, ptr {next}");
          var type = new TupleTypeSymbol([texts, TypeSymbol.Int]);
          var first = Temp();
          Emit($"{first} = insertvalue {Ir(type)} zeroinitializer, ptr {lines}, 0");
          var both = Temp();
          Emit($"{both} = insertvalue {Ir(type)} {first}, i64 {after}, 1");
          return new V(both, type);
        });
      case ("std.system.write_text", [var path, var text, var append]):
        return Fallible(resultType, span, [path, text], (kind, detail) =>
        {
          Emit($"call void @fors_sys_write_text(ptr {path.Ir}, ptr {text.Ir}, i1 zeroext {append.Ir}, " +
               $"ptr {kind}, ptr {detail})");
          return V.None;
        });
      case ("std.system.path_kind", [var path]):
      {
        var kind = Temp();
        Emit($"{kind} = call ptr @fors_sys_path_kind(ptr {path.Ir})");
        Release(path);
        return new V(kind, TypeSymbol.String);
      }
      case ("std.system.list_directory", [var path]):
        return Fallible(resultType, span, [path], (kind, detail) =>
        {
          var names = Temp();
          Emit($"{names} = call ptr @fors_sys_list_directory(ptr {path.Ir}, ptr {Desc(TypeSymbol.String)}, " +
               $"ptr {kind}, ptr {detail})");
          return new V(names, texts);
        });
      case ("std.system.create_directory" or "std.system.remove_path", [var path]):
        return Change(name == "std.system.create_directory" ? 0 : 1, path, null, resultType, span);
      case ("std.system.move_path" or "std.system.copy_file", [var from, var to]):
        return Change(name == "std.system.move_path" ? 2 : 3, from, to, resultType, span);
      case ("std.system.environment", [var variable]):
      {
        var value = Temp();
        Emit($"{value} = call ptr @fors_sys_environment(ptr {variable.Ir})");
        Release(variable);
        return new V(value, TypeSymbol.Optional(TypeSymbol.String));
      }
      case ("std.system.tz_embedded", [var zone]):
      {
        var data = Temp();
        Emit($"{data} = call ptr @fors_sys_tz_embedded(ptr {zone.Ir})");
        Release(zone);
        return new V(data, TypeSymbol.Optional(TypeSymbol.Bytes));
      }
      case ("std.system.tz_embedded_names", []):
      {
        var list = Temp();
        Emit($"{list} = call ptr @fors_sys_tz_embedded_names(ptr {Desc(TypeSymbol.String)})");
        return new V(list, texts);
      }
      case ("std.system.tz_embedded_version", []):
      {
        var version = Temp();
        Emit($"{version} = call ptr @fors_sys_tz_embedded_version()");
        return new V(version, TypeSymbol.String);
      }
      case ("std.system.tz_host_zone", []):
      {
        var zone = Temp();
        Emit($"{zone} = call ptr @fors_sys_tz_host_zone()");
        return new V(zone, TypeSymbol.Optional(TypeSymbol.String));
      }
      case ("std.system.link_target", [var path]):
      {
        var target = Temp();
        Emit($"{target} = call ptr @fors_sys_link_target(ptr {path.Ir})");
        Release(path);
        return new V(target, TypeSymbol.Optional(TypeSymbol.String));
      }
      case ("std.system.arguments", []):
      {
        var list = Temp();
        Emit($"{list} = call ptr @fors_sys_arguments(ptr {Desc(TypeSymbol.String)})");
        return new V(list, texts);
      }
      case ("std.system.read_line", []):
      {
        var line = Temp();
        Emit($"{line} = call ptr @fors_sys_read_line()");
        return new V(line, TypeSymbol.Optional(TypeSymbol.String));
      }
      case ("std.system.read_all", []):
      {
        var all = Temp();
        Emit($"{all} = call ptr @fors_sys_read_all()");
        return new V(all, TypeSymbol.String);
      }
      case ("std.system.write_error", [var text]):
        Emit($"call void @fors_sys_write_error(ptr {text.Ir})");
        Release(text);
        return V.None;
      case ("std.system.clock_nanoseconds" or "std.system.monotonic_nanoseconds", []):
      {
        var now = Temp();
        Emit($"{now} = call i64 @fors_sys_clock(i64 {(name == "std.system.clock_nanoseconds" ? 0 : 1)})");
        return new V(now, TypeSymbol.Int);
      }
      case ("std.system.utc_offset_seconds", []):
      {
        var offset = Temp();
        Emit($"{offset} = call i64 @fors_sys_utc_offset()");
        return new V(offset, TypeSymbol.Int);
      }
      case ("std.system.sleep_nanoseconds", [var nanoseconds]):
      {
        var negative = Temp();
        Emit($"{negative} = icmp slt i64 {nanoseconds.Ir}, 0");
        FailWithIf(negative, b =>
        {
          WriteBytes(b, "can't sleep a negative time, ");
          Emit($"call void @fors_write_int(ptr {b}, i64 {nanoseconds.Ir})");
          WriteBytes(b, " nanoseconds");
        }, span);
        Emit($"call void @fors_sys_sleep(i64 {nanoseconds.Ir})");
        // a waiting point, where a cancelled task stops
        CheckFailing();
        return V.None;
      }
      case ("std.project.path", [var relative]):
      {
        var folder = inputs.ProjectFolder is { } projectFolder ? Text(projectFolder) : "null";
        var path = Temp();
        Emit($"{path} = call ptr @fors_project_path(ptr {relative.Ir}, ptr {folder})");
        Release(relative);
        return new V(path, TypeSymbol.String);
      }
      case ("std.project.here", [var relative]):
      {
        // the folder of the file the call is written in, known now
        var path = Temp();
        var written = Path.GetDirectoryName(Path.GetFullPath(span.Start.File ?? file))!;
        Emit($"{path} = call ptr @fors_project_path(ptr {relative.Ir}, ptr {Text(written)})");
        Release(relative);
        return new V(path, TypeSymbol.String);
      }
      case ("std.project.configuration", []):
        return new V(Text(Pipeline.BuildConfiguration), TypeSymbol.String);
      case ("assert_eq", [var actual, var expected]):
      {
        // on failure, both values as the VM shows them, for `fors test`
        var other = Coerce(expected, actual.Type, span);
        var equal = Equal(actual, other);
        var fail = NewLabel("fail");
        var ok = NewLabel("ok");
        Terminate($"br i1 {equal}, label %{ok}, label %{fail}");
        StartBlock(fail);
        var shownExpected = Shown(other);
        var shownActual = Shown(actual);
        Emit($"call void @fors_test_assertion(ptr {shownExpected}, ptr {shownActual})");
        var builder = Temp();
        Emit($"{builder} = call ptr @fors_builder_new()");
        WriteBytes(builder, "assert_eq failed");
        var message = Temp();
        Emit($"{message} = call ptr @fors_builder_finish(ptr {builder})");
        FailWith(message, span, actual, other, new V(shownExpected, TypeSymbol.String),
          new V(shownActual, TypeSymbol.String));
        StartBlock(ok);
        Release(actual);
        Release(other);
        return V.None;
      }
    }

    return null;
  }

  // A value as text, as it shows inside a list (text quoted).
  private string Shown(V value)
  {
    var builder = Temp();
    Emit($"{builder} = call ptr @fors_builder_new()");
    Write(builder, value);
    var text = Temp();
    Emit($"{text} = call ptr @fors_builder_finish(ptr {builder})");
    return text;
  }

  // create_directory, remove_path, move_path or copy_file.
  private V Change(int which, V path, V? to, TypeSymbol? resultType, Span span) =>
    Fallible(resultType, span, to is { } target ? [path, target] : [path], (kind, detail) =>
    {
      Emit($"call void @fors_sys_change(i64 {which}, ptr {path.Ir}, ptr {to?.Ir ?? "null"}, " +
           $"ptr {kind}, ptr {detail})");
      return V.None;
    });

  // A primitive that may fail: `call` runs it with the two out pointers and
  // gives its value; the arguments are released after; the Result is an Ok
  // of the value, or an Err of the kind and the detail.
  private V Fallible(TypeSymbol? resultType, Span span, IReadOnlyList<V> borrowed, Func<string, string, V> call)
  {
    if (resultType is not EnumTypeSymbol result || !IsResult(result))
    {
      return Unsupported("this system call", span);
    }

    var kind = Alloca("ptr", "kind");
    var detail = Alloca("ptr", "detail");
    Emit($"store ptr null, ptr {kind}");
    Emit($"store ptr null, ptr {detail}");
    var value = call(kind, detail);
    foreach (var argument in borrowed)
    {
      Release(argument);
    }

    var failedKind = Temp();
    Emit($"{failedKind} = load ptr, ptr {kind}");
    var failed = Temp();
    Emit($"{failed} = icmp ne ptr {failedKind}, null");
    var ok = result.Definition.Cases[0];
    var err = result.Definition.Cases[1];
    return Branch(failed, result, () =>
    {
      var failedDetail = Temp();
      Emit($"{failedDetail} = load ptr, ptr {detail}");
      var errorType = result.ValueTypes(err)[0];
      var pair = Temp();
      Emit($"{pair} = insertvalue {{ ptr, ptr }} zeroinitializer, ptr {failedKind}, 0");
      var both = Temp();
      Emit($"{both} = insertvalue {{ ptr, ptr }} {pair}, ptr {failedDetail}, 1");
      var error = new V(both, new TupleTypeSymbol([TypeSymbol.String, TypeSymbol.String]));
      return MakeCase(result, err, [Coerce(error, errorType, span)]);
    }, () => MakeCase(result, ok, [Coerce(value, result.ValueTypes(ok)[0], span)]), span);
  }
}
