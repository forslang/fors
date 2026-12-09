using Fors.Checking;

namespace Fors.Llvm;

// Bytes natively: a block with text's layout (a count, a length, then the
// bytes), so text's retain, release, concat, equal and compare serve them,
// `"hé" >> bytes` is the text's own block, and the rest is the runtime's
// binary module.
internal sealed partial class LlvmEmitter
{
  private const string BinaryHeader = """
    declare ptr @fors_bytes_from_list(ptr, ptr)
    declare ptr @fors_bytes_slice(ptr, i64, i64)
    declare ptr @fors_bytes_to_text(ptr, ptr)
    declare ptr @fors_bytes_to_list(ptr, ptr)
    declare ptr @fors_bytes_to_hex(ptr)
    declare ptr @fors_bytes_from_hex(ptr)
    declare ptr @fors_bytes_to_base64(ptr, i1 zeroext)
    declare ptr @fors_bytes_from_base64(ptr, i1 zeroext)
    declare i64 @fors_bytes_index_of(ptr, ptr)
    declare zeroext i1 @fors_bytes_has_end(ptr, ptr, i1 zeroext)
    declare void @fors_write_byte_list(ptr, ptr)
    declare ptr @fors_sys_read_bytes(ptr, ptr, ptr)

    """;

  // How many bytes: in the block, after its count.
  private string BytesLength(string data)
  {
    var address = Temp();
    Emit($"{address} = getelementptr inbounds i8, ptr {data}, i64 8");
    var length = Temp();
    Emit($"{length} = load i64, ptr {address}");
    return length;
  }

  // The byte at index, as an int.
  private V ByteAt(string data, string index)
  {
    var address = Temp();
    Emit($"{address} = getelementptr inbounds i8, ptr {data}, i64 16");
    var at = Temp();
    Emit($"{at} = getelementptr inbounds i8, ptr {address}, i64 {index}");
    var loaded = Temp();
    Emit($"{loaded} = load i8, ptr {at}");
    var number = Temp();
    Emit($"{number} = zext i8 {loaded} to i64");
    return new V(number, TypeSymbol.Int);
  }

  private static string Url(string name) => name.EndsWith("url", StringComparison.Ordinal) ? "true" : "false";

  private V? EmitBinaryBuiltin(string name, List<V> arguments, Syntax.CallExpression e, TypeSymbol? resultType)
  {
    var span = e.Span;
    switch (name, arguments)
    {
      case ("bytes", [var text]) when text.Type == TypeSymbol.String:
        // the same block, taken over
        return text with { Type = TypeSymbol.Bytes };
      case ("bytes", [{ Type: ListTypeSymbol } items]):
      {
        var bad = Alloca("i64", "bad");
        var made = Temp();
        Emit($"{made} = call ptr @fors_bytes_from_list(ptr {items.Ir}, ptr {bad})");
        var failed = Temp();
        Emit($"{failed} = icmp eq ptr {made}, null");
        FailWithIf(failed, b =>
        {
          var number = Temp();
          Emit($"{number} = load i64, ptr {bad}");
          Emit($"call void @fors_write_int(ptr {b}, i64 {number})");
          WriteBytes(b, " is not a byte (bytes are from 0 to 255)");
        }, span, items);
        Release(items);
        return new V(made, TypeSymbol.Bytes);
      }
      case ("length", [var data]) when data.Type == TypeSymbol.Bytes:
      {
        var length = BytesLength(data.Ir);
        Release(data);
        return new V(length, TypeSymbol.Int);
      }
      case ("get", [var data, var index]) when data.Type == TypeSymbol.Bytes:
      {
        var type = (OptionalTypeSymbol)TypeSymbol.Optional(TypeSymbol.Int);
        var notNegative = Temp();
        Emit($"{notNegative} = icmp sge i64 {index.Ir}, 0");
        var below = Temp();
        Emit($"{below} = icmp slt i64 {index.Ir}, {BytesLength(data.Ir)}");
        var inside = Temp();
        Emit($"{inside} = and i1 {notNegative}, {below}");
        var result = Branch(inside, type, () => ByteAt(data.Ir, index.Ir), () => new V(Zero(type), type), span);
        Release(data);
        return result;
      }
      case ("slice", [var data, var range]) when data.Type == TypeSymbol.Bytes:
      {
        var start = ExtractItem(range, 0);
        var negative = Temp();
        Emit($"{negative} = icmp slt i64 {start.Ir}, 0");
        FailWithIf(negative, b =>
        {
          WriteBytes(b, "a slice can't start at ");
          Emit($"call void @fors_write_int(ptr {b}, i64 {start.Ir})");
          WriteBytes(b, " (positions count from 0)");
        }, span, data);
        var sliced = Temp();
        Emit($"{sliced} = call ptr @fors_bytes_slice(ptr {data.Ir}, i64 {start.Ir}, i64 {ExtractItem(range, 1).Ir})");
        Release(data);
        return new V(sliced, TypeSymbol.Bytes);
      }
      case ("std.binary.to_text", [var data]) when resultType is EnumTypeSymbol result && IsResult(result):
      {
        var at = Alloca("i64", "at");
        var text = Temp();
        Emit($"{text} = call ptr @fors_bytes_to_text(ptr {data.Ir}, ptr {at})");
        Release(data);
        var failed = Temp();
        Emit($"{failed} = icmp eq ptr {text}, null");
        var ok = result.Definition.Cases[0];
        var err = result.Definition.Cases[1];
        return Branch(failed, result, () =>
        {
          var builder = Temp();
          Emit($"{builder} = call ptr @fors_builder_new()");
          WriteBytes(builder, "the bytes aren't UTF-8 (at byte ");
          var where = Temp();
          Emit($"{where} = load i64, ptr {at}");
          Emit($"call void @fors_write_int(ptr {builder}, i64 {where})");
          WriteBytes(builder, ")");
          var message = Temp();
          Emit($"{message} = call ptr @fors_builder_finish(ptr {builder})");
          return MakeCase(result, err, [new V(message, TypeSymbol.String)]);
        }, () => MakeCase(result, ok, [new V(text, TypeSymbol.String)]), span);
      }
      case ("std.binary.to_list", [var data]):
      {
        var made = Temp();
        Emit($"{made} = call ptr @fors_bytes_to_list(ptr {data.Ir}, ptr {Desc(TypeSymbol.Int)})");
        Release(data);
        return new V(made, new ListTypeSymbol(TypeSymbol.Int));
      }
      case ("std.binary.to_hex", [var data]):
      {
        var hex = Temp();
        Emit($"{hex} = call ptr @fors_bytes_to_hex(ptr {data.Ir})");
        Release(data);
        return new V(hex, TypeSymbol.String);
      }
      case ("std.binary.from_hex", [var hex]) when resultType is EnumTypeSymbol result && IsResult(result):
      {
        var made = Temp();
        Emit($"{made} = call ptr @fors_bytes_from_hex(ptr {hex.Ir})");
        var failed = Temp();
        Emit($"{failed} = icmp eq ptr {made}, null");
        var ok = result.Definition.Cases[0];
        var err = result.Definition.Cases[1];
        var value = Branch(failed, result, () =>
        {
          var builder = Temp();
          Emit($"{builder} = call ptr @fors_builder_new()");
          WriteBytes(builder, "\"");
          Emit($"call void @fors_write_text(ptr {builder}, ptr {hex.Ir})");
          WriteBytes(builder, "\" isn't hex: two digits, 0-9 and a-f, a byte");
          var message = Temp();
          Emit($"{message} = call ptr @fors_builder_finish(ptr {builder})");
          return MakeCase(result, err, [new V(message, TypeSymbol.String)]);
        }, () => MakeCase(result, ok, [new V(made, TypeSymbol.Bytes)]), span);
        Release(hex);
        return value;
      }
      case ("std.binary.to_base64" or "std.binary.to_base64url", [var data]):
      {
        var text = Temp();
        Emit($"{text} = call ptr @fors_bytes_to_base64(ptr {data.Ir}, i1 zeroext {Url(name)})");
        Release(data);
        return new V(text, TypeSymbol.String);
      }
      case ("std.binary.from_base64" or "std.binary.from_base64url", [var text])
        when resultType is EnumTypeSymbol result && IsResult(result):
      {
        var made = Temp();
        Emit($"{made} = call ptr @fors_bytes_from_base64(ptr {text.Ir}, i1 zeroext {Url(name)})");
        var failed = Temp();
        Emit($"{failed} = icmp eq ptr {made}, null");
        var ok = result.Definition.Cases[0];
        var err = result.Definition.Cases[1];
        var value = Branch(failed, result, () =>
        {
          var builder = Temp();
          Emit($"{builder} = call ptr @fors_builder_new()");
          WriteBytes(builder, "\"");
          Emit($"call void @fors_write_text(ptr {builder}, ptr {text.Ir})");
          WriteBytes(builder, name.EndsWith("url", StringComparison.Ordinal) ? "\" isn't base64url" : "\" isn't base64");
          var message = Temp();
          Emit($"{message} = call ptr @fors_builder_finish(ptr {builder})");
          return MakeCase(result, err, [new V(message, TypeSymbol.String)]);
        }, () => MakeCase(result, ok, [new V(made, TypeSymbol.Bytes)]), span);
        Release(text);
        return value;
      }
      case ("std.binary.index_of", [var data, var part]):
      {
        var at = Temp();
        Emit($"{at} = call i64 @fors_bytes_index_of(ptr {data.Ir}, ptr {part.Ir})");
        Release(data);
        Release(part);
        var found = Temp();
        Emit($"{found} = icmp sge i64 {at}, 0");
        var type = (OptionalTypeSymbol)TypeSymbol.Optional(TypeSymbol.Int);
        return Branch(found, type, () => new V(at, TypeSymbol.Int), () => new V(Zero(type), type), span);
      }
      case ("std.binary.starts_with" or "std.binary.ends_with", [var data, var part]):
      {
        var has = Temp();
        Emit($"{has} = call zeroext i1 @fors_bytes_has_end(ptr {data.Ir}, ptr {part.Ir}, " +
             $"i1 zeroext {(name == "std.binary.ends_with" ? "true" : "false")})");
        Release(data);
        Release(part);
        return new V(has, TypeSymbol.Bool);
      }
      case ("std.system.read_bytes", [var path]):
        return Fallible(resultType, span, [path], (kind, detail) =>
        {
          var data = Temp();
          Emit($"{data} = call ptr @fors_sys_read_bytes(ptr {path.Ir}, ptr {kind}, ptr {detail})");
          return new V(data, TypeSymbol.Bytes);
        });
      // bytes have text's block, which write_text writes as it is
      case ("std.system.write_bytes", [var path, var data, var append]):
        return Fallible(resultType, span, [path, data], (kind, detail) =>
        {
          Emit($"call void @fors_sys_write_text(ptr {path.Ir}, ptr {data.Ir}, i1 zeroext {append.Ir}, " +
               $"ptr {kind}, ptr {detail})");
          return V.None;
        });
      default:
        return null;
    }
  }
}
