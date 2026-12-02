using Fors.Checking;
using Fors.Syntax;

namespace Fors.Llvm;

// std.tasks natively (runtime/src/tasks.rs). Tasks run in parallel, and
// reference counts are plain integers, so no value is ever held by two
// tasks: what a task is started with (its closure) and every message sent
// are copied for the task receiving them, its value is copied for each
// task waiting for it, and the program's immutable globals, which any task
// may read, are frozen (made constants, whose counts nothing changes)
// before the main task starts one. Copying and freezing are written once
// per type (`@share.N`, taking whether to freeze); a list's items are
// copied through its descriptor's share function, a function value's
// captured values through the share function its block's vtable holds.
internal sealed partial class LlvmEmitter
{
  private const string TasksHeader = """
    declare void @fors_handle_retain(ptr)
    declare void @fors_handle_release(ptr)
    declare ptr @fors_handle_share(ptr, i1 zeroext)
    declare void @fors_handle_write(ptr, ptr)
    declare void @fors_set_freezer(ptr)
    declare ptr @fors_scope_enter()
    declare void @fors_scope_leave(ptr)
    declare ptr @fors_task_spawn(ptr, ptr, ptr)
    declare ptr @fors_task_result(i64, ptr)
    declare ptr @fors_task_wait(ptr)
    declare zeroext i1 @fors_task_wait_for(ptr, i64)
    declare void @fors_task_cancel(ptr)
    declare ptr @fors_channel_new(i64)
    declare void @fors_channel_send(ptr, ptr, i64, ptr)
    declare ptr @fors_channel_receive(ptr)
    declare ptr @fors_channel_try_receive(ptr, ptr)
    declare void @fors_channel_wait_any(ptr, i64, i64)
    declare void @fors_channel_close(ptr)
    declare ptr @fors_text_share(ptr, i1 zeroext)
    declare ptr @fors_list_share(ptr, i1 zeroext)
    declare ptr @fors_tree_share(ptr, i1 zeroext)
    declare void @fors_object_freeze(ptr)

    """;

  // Copying and freezing

  // A copy of the value for another task (freeze "false"), owned by the
  // caller, the value itself borrowed; or (freeze "true") the value made a
  // constant, given back as it is.
  private V Share(V value, string freeze)
  {
    var type = value.Type;
    if (!IsCounted(type) || value.Ir.StartsWith("@text.", StringComparison.Ordinal) || value.Ir == "null")
    {
      return value;
    }

    var name = SharedHelper("share", type, Ir(type), $"{Ir(type)} %v, i1 %freeze", () =>
    {
      var v = new V("%v", type);
      Terminate($"ret {Ir(type)} {WriteShare(v, "%freeze").Ir}");
    });
    var result = Temp();
    Emit($"{result} = call {Ir(type)} {name}({Ir(type)} {value.Ir}, i1 {freeze})");
    return new V(result, type);
  }

  // The body of a type's share function.
  private V WriteShare(V v, string freeze)
  {
    var type = v.Type;
    if (Stripped(type) is MapTypeSymbol or SetTypeSymbol)
    {
      return Call("@fors_tree_share", v, freeze);
    }

    switch (Underlying(Stripped(type)))
    {
      case var t when t == TypeSymbol.String || t == TypeSymbol.Bytes:
        return Call("@fors_text_share", v, freeze);
      case ListTypeSymbol:
        return Call("@fors_list_share", v, freeze);
      case var t when t == TypeSymbol.Handle:
        return Call("@fors_handle_share", v, freeze);
      case FunctionTypeSymbol:
        return new V(CallClosureShare(v.Ir, freeze), type);
      case StructTypeSymbol or EnumTypeSymbol:
        return ShareObject(v, freeze);
      case TupleTypeSymbol tuple:
      {
        var current = v.Ir;
        for (var i = 0; i < tuple.Elements.Count; i++)
        {
          if (!IsCounted(tuple.Elements[i]))
          {
            continue;
          }

          var item = Share(ExtractItem(v, i), freeze);
          var next = Temp();
          Emit($"{next} = insertvalue {Ir(type)} {current}, {Ir(tuple.Elements[i])} {item.Ir}, {i}");
          current = next;
        }

        return new V(current, type);
      }
      case OptionalTypeSymbol optional:
      {
        var present = IsPresent(v);
        var start = _f.Label;
        var some = NewLabel("some");
        var end = NewLabel("end");
        Terminate($"br i1 {present}, label %{some}, label %{end}");
        StartBlock(some);
        var shared = Wrap(Share(Unwrap(v), freeze), optional);
        var someEnd = _f.Label;
        Terminate($"br label %{end}");
        StartBlock(end);
        var result = Temp();
        Emit($"{result} = phi {Ir(type)} [ {v.Ir}, %{start} ], [ {shared.Ir}, %{someEnd} ]");
        return new V(result, type);
      }
      default:
        return v;
    }

    V Call(string function, V value, string freezing)
    {
      var result = Temp();
      Emit($"{result} = call ptr {function}(ptr {value.Ir}, i1 zeroext {freezing})");
      return new V(result, value.Type);
    }
  }

  // A struct or an enum value: a constant (or none) as it is; frozen in
  // place, or copied into a new block, part by part.
  private V ShareObject(V v, string freeze)
  {
    var type = v.Type;
    var objectType = Stripped(type);
    var start = _f.Label;
    var isNull = Temp();
    Emit($"{isNull} = icmp eq ptr {v.Ir}, null");
    var notNull = NewLabel("object");
    var asItIs = NewLabel("as.it.is");
    Terminate($"br i1 {isNull}, label %{asItIs}, label %{notNull}");
    StartBlock(notNull);
    var count = Temp();
    Emit($"{count} = load i64, ptr {v.Ir}");
    var constant = Temp();
    Emit($"{constant} = icmp eq i64 {count}, -1");
    var live = NewLabel("live");
    Terminate($"br i1 {constant}, label %{asItIs}, label %{live}");
    StartBlock(live);
    var freezing = NewLabel("freezing");
    var copying = NewLabel("copying");
    Terminate($"br i1 {freeze}, label %{freezing}, label %{copying}");

    StartBlock(freezing);
    Emit($"call void @fors_object_freeze(ptr {v.Ir})");
    ForEachObjectPart(v, objectType, (part, _) => Share(part, "true"));
    Terminate($"br label %{asItIs}");

    StartBlock(copying);
    var size = objectType is StructTypeSymbol s ? ObjectSize(s) : ObjectSize((EnumTypeSymbol)objectType);
    var copy = Temp();
    Emit($"{copy} = call ptr @fors_alloc(i64 {size})");
    Emit($"store i64 1, ptr {copy}");
    if (objectType is EnumTypeSymbol)
    {
      var tag = CaseOf(v);
      var tagAddress = Temp();
      Emit($"{tagAddress} = getelementptr inbounds {{ i64, i64 }}, ptr {copy}, i32 0, i32 1");
      Emit($"store i64 {tag}, ptr {tagAddress}");
    }

    ForEachObjectPart(v, objectType, (part, address) =>
    {
      var shared = IsCounted(part.Type) ? Share(part, "false") : part;
      var target = Temp();
      Emit($"{target} = getelementptr inbounds i8, ptr {copy}, i64 {address}");
      Emit($"store {Ir(part.Type)} {shared.Ir}, ptr {target}");
      return shared;
    }, everyPart: true);
    var copied = _f.Label;
    var end = NewLabel("shared");
    Terminate($"br label %{end}");

    StartBlock(asItIs);
    Terminate($"br label %{end}");
    StartBlock(end);
    var result = Temp();
    Emit($"{result} = phi ptr [ {v.Ir}, %{asItIs} ], [ {copy}, %{copied} ]");
    _ = start;
    return new V(result, type);
  }

  // Each part of a struct (its fields) or of an enum value (the values of
  // its case), with the part's offset in the block: the counted ones, or
  // with `everyPart` all of them.
  private void ForEachObjectPart(V v, TypeSymbol objectType, Func<V, int, V> use, bool everyPart = false)
  {
    if (objectType is StructTypeSymbol structType)
    {
      var fields = structType.Fields.Select(f => f.Type).ToList();
      for (var i = 0; i < fields.Count; i++)
      {
        if (everyPart || IsCounted(fields[i]))
        {
          use(LoadField(new V(v.Ir, structType), i, retain: false), Offset([TypeSymbol.Int, .. fields], i + 1));
        }
      }

      return;
    }

    var enumType = (EnumTypeSymbol)objectType;
    ForEachCase(new V(v.Ir, enumType), enumType, (info, values) =>
    {
      for (var i = 0; i < values.Count; i++)
      {
        if (everyPart || IsCounted(values[i]))
        {
          use(LoadCaseValue(new V(v.Ir, enumType), enumType, info, i, retain: false),
            Offset([TypeSymbol.Int, TypeSymbol.Int, .. values], i + 2));
        }
      }
    });
  }

  // Where field `index` of a block laid out as `fields` starts.
  private int Offset(IReadOnlyList<TypeSymbol> fields, int index)
  {
    var offset = 0;
    for (var i = 0; i <= index; i++)
    {
      var (size, align) = Layout(fields[i]);
      offset = (offset + align - 1) / align * align;
      if (i == index)
      {
        return offset;
      }

      offset += size;
    }

    return offset;
  }

  // A function value's block: none or a constant as it is, otherwise what
  // its vtable's share function makes of it.
  private string CallClosureShare(string block, string freeze)
  {
    var name = "@fors.closure.share";
    if (_made.Add(name))
    {
      var saved = _f;
      _f = new Body { Checks = false, ReturnIr = "ptr" };
      var isNull = Temp();
      Emit($"{isNull} = icmp eq ptr %o, null");
      var notNull = NewLabel("block");
      var asItIs = NewLabel("as.it.is");
      Terminate($"br i1 {isNull}, label %{asItIs}, label %{notNull}");
      StartBlock(notNull);
      var count = Temp();
      Emit($"{count} = load i64, ptr %o");
      var constant = Temp();
      Emit($"{constant} = icmp eq i64 {count}, -1");
      var live = NewLabel("live");
      Terminate($"br i1 {constant}, label %{asItIs}, label %{live}");
      StartBlock(live);
      var vtableAddress = Temp();
      Emit($"{vtableAddress} = getelementptr inbounds {ClosureIr}, ptr %o, i32 0, i32 2");
      var vtable = Temp();
      Emit($"{vtable} = load ptr, ptr {vtableAddress}");
      var shareAddress = Temp();
      Emit($"{shareAddress} = getelementptr inbounds {{ ptr, ptr }}, ptr {vtable}, i32 0, i32 1");
      var share = Temp();
      Emit($"{share} = load ptr, ptr {shareAddress}");
      var shared = Temp();
      Emit($"{shared} = call ptr {share}(ptr %o, i1 %freeze)");
      Terminate($"ret ptr {shared}");
      StartBlock(asItIs);
      Terminate("ret ptr %o");
      _helpers.Append($"define internal ptr {name}(ptr %o, i1 %freeze) {{\nentry:\n{BodyText()}}}\n\n");
      _f = saved;
    }

    var result = Temp();
    Emit($"{result} = call ptr {name}(ptr {block}, i1 {freeze})");
    return result;
  }

  // A function value's vtable, for blocks laid out as `blockIr` (count,
  // code, vtable, name, then the captured values) and released by
  // `release`: { release, share }, share freezing the block or copying it
  // with its captured values.
  private string ClosureVtable(string release, string blockIr, int size, IReadOnlyList<TypeSymbol> captured,
    int firstCaptured = 4)
  {
    var vtable = $"{release}.vt";
    if (!_made.Add(vtable))
    {
      return vtable;
    }

    var saved = _f;
    _f = new Body { Checks = false, ReturnIr = "ptr" };
    var freezing = NewLabel("freezing");
    var copying = NewLabel("copying");
    Terminate($"br i1 %freeze, label %{freezing}, label %{copying}");

    StartBlock(freezing);
    Emit("call void @fors_object_freeze(ptr %o)");
    for (var i = 0; i < captured.Count; i++)
    {
      if (IsCounted(captured[i]))
      {
        Share(LoadCaptured(blockIr, "%o", i + firstCaptured, captured[i]), "true");
      }
    }

    Terminate("ret ptr %o");

    StartBlock(copying);
    var copy = Temp();
    Emit($"{copy} = call ptr @fors_alloc(i64 {size})");
    Emit($"store i64 1, ptr {copy}");
    for (var i = 1; i < firstCaptured; i++)
    {
      var field = LoadCaptured(blockIr, "%o", i, TypeSymbol.Int, "ptr");
      StoreField(blockIr, copy, i, "ptr", field.Ir);
    }

    for (var i = 0; i < captured.Count; i++)
    {
      var value = LoadCaptured(blockIr, "%o", i + firstCaptured, captured[i]);
      var shared = Share(value, "false");
      StoreField(blockIr, copy, i + firstCaptured, Ir(captured[i]), shared.Ir);
    }

    Terminate($"ret ptr {copy}");
    _lambdas.Append($"define internal ptr {release}.share(ptr %o, i1 %freeze) {{\nentry:\n{BodyText()}}}\n\n");
    _lambdas.Append($"{vtable} = internal constant {{ ptr, ptr }} {{ ptr {release}, ptr {release}.share }}\n\n");
    _f = saved;
    return vtable;
  }

  private V LoadCaptured(string blockIr, string block, int index, TypeSymbol type, string? ir = null)
  {
    var address = Temp();
    Emit($"{address} = getelementptr inbounds {blockIr}, ptr {block}, i32 0, i32 {index}");
    var value = Temp();
    Emit($"{value} = load {ir ?? Ir(type)}, ptr {address}");
    return new V(value, type);
  }

  // A function written once per type, its body without the error flag's
  // checks (copying and freezing call no Fors code).
  private string SharedHelper(string op, TypeSymbol type, string returns, string parameters, Action write)
  {
    var name = $"@{op}.{TypeId(type)}";
    if (!_made.Add(name))
    {
      return name;
    }

    var saved = _f;
    _f = new Body { Checks = false, ReturnIr = returns };
    write();
    _helpers.Append($"; {type}\ndefine internal {returns} {name}({parameters}) {{\nentry:\n{BodyText()}}}\n\n");
    _f = saved;
    return name;
  }

  // The descriptor's share function: the value at `%s` copied to `%d`, or
  // frozen in place.
  private string SlotShare(TypeSymbol type) =>
    SharedHelper("slot.share", type, "void", "ptr %d, ptr %s, i1 %freeze", () =>
    {
      var shared = Share(LoadSlot(type), "%freeze");
      var freezing = NewLabel("freezing");
      var copying = NewLabel("copying");
      Terminate($"br i1 %freeze, label %{freezing}, label %{copying}");
      StartBlock(copying);
      Emit($"store {Ir(type)} {shared.Ir}, ptr %d");
      Terminate("ret void");
      StartBlock(freezing);
      Terminate("ret void");
    });

  // The function freezing the program's immutable globals, which the main
  // task's first `spawn` (and each after) calls through the runtime.
  private string FreezeGlobals()
  {
    var saved = _f;
    _f = new Body { Checks = false, ReturnIr = "void" };
    foreach (var global in _immutableGlobals)
    {
      var value = Temp();
      Emit($"{value} = load {Ir(global.Type)}, ptr {global.Pointer}");
      Share(new V(value, global.Type), "true");
    }

    Terminate("ret void");
    var text = $"define internal void @fors.freeze_globals() {{\nentry:\n{BodyText()}}}\n\n";
    _f = saved;
    return text;
  }

  // The natives std.tasks is written over

  private V? EmitTaskBuiltin(string name, List<V> arguments, CallExpression e, TypeSymbol? resultType)
  {
    switch (name, arguments)
    {
      case ("std.system.task_scope", [var body]):
        return EmitScope(body, resultType, e);
      case ("std.system.task_spawn", [var scope, var work]):
      {
        if (work.Type is not FunctionTypeSymbol type)
        {
          return Unsupported("this spawn", e.Span);
        }

        var copy = Share(work, "false");
        Release(work);
        var task = Temp();
        Emit($"{task} = call ptr @fors_task_spawn(ptr {scope.Ir}, ptr {copy.Ir}, ptr {TaskEntry(type)})");
        Release(scope);
        CheckFailing();
        return new V(task, TypeSymbol.Handle);
      }
      case ("std.system.task_wait", [var task]):
      {
        var type = resultType ?? TypeSymbol.None;
        var slot = Temp();
        Emit($"{slot} = call ptr @fors_task_wait(ptr {task.Ir})");
        if (IsVoid(type))
        {
          Release(task);
          CheckFailing();
          return V.None;
        }

        // a copy for this task (others may wait for the same one), made
        // before the handle goes, which may free the task and its value;
        // nothing when it failed or this task was cancelled
        var got = Temp();
        Emit($"{got} = icmp ne ptr {slot}, null");
        var start = _f.Label;
        var copying = NewLabel("copying");
        var end = NewLabel("end");
        Terminate($"br i1 {got}, label %{copying}, label %{end}");
        StartBlock(copying);
        var copy = Share(LoadSlot(type, slot), "false");
        var copied = _f.Label;
        Terminate($"br label %{end}");
        StartBlock(end);
        var value = Temp();
        Emit($"{value} = phi {Ir(type)} [ {Zero(type)}, %{start} ], [ {copy.Ir}, %{copied} ]");
        Release(task);
        CheckFailing();
        return new V(value, type);
      }
      case ("std.system.task_wait_for", [var task, var nanoseconds]):
      {
        var ended = Temp();
        Emit($"{ended} = call zeroext i1 @fors_task_wait_for(ptr {task.Ir}, i64 {nanoseconds.Ir})");
        Release(task);
        CheckFailing();
        return new V(ended, TypeSymbol.Bool);
      }
      case ("std.system.task_cancel", [var task]):
        Emit($"call void @fors_task_cancel(ptr {task.Ir})");
        Release(task);
        return V.None;
      case ("std.system.channel_new", [var capacity]):
      {
        var channel = Temp();
        Emit($"{channel} = call ptr @fors_channel_new(i64 {capacity.Ir})");
        return new V(channel, TypeSymbol.Handle);
      }
      case ("std.system.channel_send", [var channel, var message]):
      {
        var type = message.Type;
        var size = Math.Max(Layout(type).Size, 8);
        var data = Temp();
        Emit($"{data} = call ptr @fors_alloc(i64 {size})");
        var copy = Share(message, "false");
        Release(message);
        Emit($"store {Ir(type)} {copy.Ir}, ptr {data}");
        Emit($"call void @fors_channel_send(ptr {channel.Ir}, ptr {data}, i64 {size}, ptr {SlotRelease(type)})");
        Release(channel);
        CheckFailing();
        return V.None;
      }
      case ("std.system.channel_receive", [var channel]):
      {
        if (resultType is not ListTypeSymbol listType)
        {
          return Unsupported("this receive", e.Span);
        }

        var type = listType.Element;
        var data = Temp();
        Emit($"{data} = call ptr @fors_channel_receive(ptr {channel.Ir})");
        Release(channel);
        CheckFailing();
        // the message moves into a list of one, its block freed; nothing
        // received (the channel closed) gives an empty list
        var got = Temp();
        Emit($"{got} = icmp ne ptr {data}, null");
        var length = Temp();
        Emit($"{length} = select i1 {got}, i64 1, i64 0");
        var list = Temp();
        Emit($"{list} = call ptr @fors_list_new(ptr {Desc(type)}, i64 {length})");
        var received = NewLabel("received");
        var end = NewLabel("end");
        Terminate($"br i1 {got}, label %{received}, label %{end}");
        StartBlock(received);
        var value = LoadSlot(type, data);
        Emit($"store {Ir(type)} {value.Ir}, ptr {ItemAddress(list, "0", type)}");
        Emit($"call void @fors_free(ptr {data}, i64 {Math.Max(Layout(type).Size, 8)})");
        StartBlock(end);
        return new V(list, listType);
      }
      case ("std.system.channel_try_receive", [var channel]):
      {
        if (resultType is not OptionalTypeSymbol { Inner: ListTypeSymbol listType })
        {
          return Unsupported("this receive", e.Span);
        }

        // 0: a message, 1: none yet (none), 2: closed and empty ([])
        var type = listType.Element;
        var outcome = Alloca("i64", "outcome");
        var data = Temp();
        Emit($"{data} = call ptr @fors_channel_try_receive(ptr {channel.Ir}, ptr {outcome})");
        Release(channel);
        var state = Temp();
        Emit($"{state} = load i64, ptr {outcome}");
        var waiting = Temp();
        Emit($"{waiting} = icmp eq i64 {state}, 1");
        var nothing = NewLabel("nothing");
        var made = NewLabel("made");
        var end = NewLabel("end");
        Terminate($"br i1 {waiting}, label %{nothing}, label %{made}");
        StartBlock(nothing);
        Terminate($"br label %{end}");
        StartBlock(made);
        var got = Temp();
        Emit($"{got} = icmp eq i64 {state}, 0");
        var length = Temp();
        Emit($"{length} = select i1 {got}, i64 1, i64 0");
        var list = Temp();
        Emit($"{list} = call ptr @fors_list_new(ptr {Desc(type)}, i64 {length})");
        var received = NewLabel("received");
        var filled = NewLabel("filled");
        Terminate($"br i1 {got}, label %{received}, label %{filled}");
        StartBlock(received);
        var value = LoadSlot(type, data);
        Emit($"store {Ir(type)} {value.Ir}, ptr {ItemAddress(list, "0", type)}");
        Emit($"call void @fors_free(ptr {data}, i64 {Math.Max(Layout(type).Size, 8)})");
        StartBlock(filled);
        Terminate($"br label %{end}");
        StartBlock(end);
        var result = Temp();
        Emit($"{result} = phi ptr [ null, %{nothing} ], [ {list}, %{filled} ]");
        return new V(result, resultType);
      }
      case ("std.system.channel_wait_any", [var channels, var nanoseconds]):
      {
        var length = LengthOf(channels.Ir);
        var first = ItemAddress(channels.Ir, "0", TypeSymbol.Handle);
        Emit($"call void @fors_channel_wait_any(ptr {first}, i64 {length}, i64 {nanoseconds.Ir})");
        Release(channels);
        CheckFailing();
        return V.None;
      }
      case ("std.system.channel_close", [var channel]):
        Emit($"call void @fors_channel_close(ptr {channel.Ir})");
        Release(channel);
        return V.None;
    }

    return null;
  }

  // The descriptor-style release of a value at an address, for a message
  // or a task's value the runtime frees.
  private string SlotRelease(TypeSymbol type) =>
    SharedHelper("slot.release.owned", type, "void", "ptr %s", () =>
    {
      Release(LoadSlot(type));
      Terminate("ret void");
    });

  // The function a task starts with: runs its closure, keeps the value it
  // gives with the runtime, and gives the closure up.
  private string TaskEntry(FunctionTypeSymbol type)
  {
    var name = $"@fors.task.{TypeId(type)}";
    if (!_made.Add(name))
    {
      return name;
    }

    var saved = _f;
    _f = new Body { Checks = false, ReturnIr = "void" };
    var closure = new V("%closure", type);
    var code = Temp();
    Emit($"{code} = getelementptr inbounds {ClosureIr}, ptr %closure, i32 0, i32 1");
    var function = Temp();
    Emit($"{function} = load ptr, ptr {code}");
    var resultType = type.ReturnType;
    if (IsVoid(resultType))
    {
      Emit($"call void {function}(ptr %closure)");
    }
    else
    {
      var value = Temp();
      Emit($"{value} = call {Ir(resultType)} {function}(ptr %closure)");
      var failed = Temp();
      Emit($"{failed} = load i8, ptr @fors_failing");
      var ok = Temp();
      Emit($"{ok} = icmp eq i8 {failed}, 0");
      var keep = NewLabel("keep");
      var done = NewLabel("done");
      Terminate($"br i1 {ok}, label %{keep}, label %{done}");
      StartBlock(keep);
      var slot = Temp();
      var size = Math.Max(Layout(resultType).Size, 8);
      Emit($"{slot} = call ptr @fors_task_result(i64 {size}, ptr {SlotRelease(resultType)})");
      Emit($"store {Ir(resultType)} {value}, ptr {slot}");
      Terminate($"br label %{done}");
      StartBlock(done);
    }

    Release(closure);
    Terminate("ret void");
    _helpers.Append($"define internal void {name}(ptr %closure) {{\nentry:\n{BodyText()}}}\n\n");
    _f = saved;
    return name;
  }

  // std.system.task_scope: a scope for the body, which is called with the
  // error flag's checks off around it, as a recover's work is; the scope's
  // end waits for its tasks and raises its failure, which the check after
  // it passes on.
  private V EmitScope(V body, TypeSymbol? resultType, CallExpression e)
  {
    if (body.Type is not FunctionTypeSymbol type)
    {
      return Unsupported("this scope", e.Span);
    }

    var scope = Temp();
    Emit($"{scope} = call ptr @fors_scope_enter()");
    Emit($"call void @fors_handle_retain(ptr {scope})");
    var checks = _f.Checks;
    _f.Checks = false;
    var value = CallCode(code: null, body, type, [new V(scope, TypeSymbol.Handle)], e, releaseBlock: true);
    _f.Checks = checks;
    Emit($"call void @fors_scope_leave(ptr {scope})");
    CheckFailing(IsCounted(value.Type) ? [value] : []);
    _ = resultType;
    return value;
  }
}
