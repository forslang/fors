using System.Globalization;
using Fors.Checking;
using Fors.Syntax;

namespace Fors.Llvm;

// The natives about text (std.strings, `slice` on text), turning text into
// numbers (`int`, `float`, `parse_int`, `parse_float`), std.floats' math,
// and `write`, `dbg`, `exit` and `assert`. The work on text is the runtime's
// (runtime/src/strings.rs); the errors are reported here, in the VM's words.
internal sealed partial class LlvmEmitter
{
  private const string TextHeader = """
    declare ptr @fors_text_chars(ptr, ptr)
    declare ptr @fors_text_lines(ptr, ptr)
    declare ptr @fors_text_split(ptr, ptr, ptr)
    declare ptr @fors_text_trim(ptr, i64)
    declare zeroext i1 @fors_text_has(ptr, ptr, i64)
    declare ptr @fors_text_join(ptr, ptr)
    declare ptr @fors_text_replace(ptr, ptr, ptr)
    declare ptr @fors_text_case(ptr, i64)
    declare i64 @fors_text_index_of(ptr, ptr)
    declare i64 @fors_text_count(ptr, ptr)
    declare ptr @fors_text_ints(ptr, ptr, ptr)
    declare ptr @fors_float_format(double, i64)
    declare zeroext i1 @fors_text_is(ptr, i64)
    declare i64 @fors_text_code(ptr)
    declare ptr @fors_text_from_code(i64)
    declare ptr @fors_text_slice(ptr, i64, i64)
    declare zeroext i1 @fors_text_parse_int(ptr, ptr)
    declare zeroext i1 @fors_text_parse_float(ptr, ptr)
    declare void @fors_write_out(ptr)
    declare void @fors_print_error(ptr)
    declare void @fors_trace(ptr, ptr, ptr, ptr)
    declare void @fors_exit(i64) noreturn
    declare double @llvm.sqrt.f64(double)
    declare i64 @llvm.ctpop.i64(i64)
    declare double @llvm.exp.f64(double)
    declare double @llvm.log.f64(double)
    declare double @llvm.log10.f64(double)
    declare double @llvm.log2.f64(double)
    declare double @llvm.sin.f64(double)
    declare double @llvm.cos.f64(double)
    declare double @llvm.pow.f64(double, double)
    declare double @llvm.trunc.f64(double)
    declare double @llvm.floor.f64(double)
    declare double @llvm.ceil.f64(double)
    declare double @llvm.round.f64(double)
    declare double @tan(double)
    declare double @asin(double)
    declare double @acos(double)
    declare double @atan(double)
    declare double @atan2(double, double)

    """;

  private V? EmitTextBuiltin(string name, List<V> arguments, CallExpression e, TypeSymbol? resultType)
  {
    var span = e.Span;
    var listOfText = new ListTypeSymbol(TypeSymbol.String);
    switch (name, arguments)
    {
      case ("std.strings.chars" or "std.strings.lines", [var text]):
        return Released(CallText($"@fors_text_{name[12..]}", listOfText, text, $"ptr {Desc(TypeSymbol.String)}"),
          text);
      case ("std.strings.split", [var text, var separator]):
        FailIfEmpty(separator, "the separator can't be empty (use 'std.strings.chars' to split into characters)",
          span, text, separator);
        return Released(CallText("@fors_text_split", listOfText, text,
          $"ptr {separator.Ir}, ptr {Desc(TypeSymbol.String)}"), text, separator);
      case ("std.strings.starts_with" or "std.strings.ends_with" or "std.strings.contains", [var text, var part]):
      {
        var which = name switch { "std.strings.starts_with" => 0, "std.strings.ends_with" => 1, _ => 2 };
        return Released(CallText("@fors_text_has", TypeSymbol.Bool, text, $"ptr {part.Ir}, i64 {which}"), text,
          part);
      }
      case ("std.strings.trim" or "std.strings.trim_start" or "std.strings.trim_end", [var text]):
      {
        var which = name switch { "std.strings.trim_start" => 1, "std.strings.trim_end" => 2, _ => 0 };
        return Released(CallText("@fors_text_trim", TypeSymbol.String, text, $"i64 {which}"), text);
      }
      case ("std.strings.join", [var items, var separator]):
        return Released(CallText("@fors_text_join", TypeSymbol.String, items, $"ptr {separator.Ir}"), items,
          separator);
      case ("std.strings.replace", [var text, var old, var replacement]):
        FailIfEmpty(old, "the text to replace can't be empty", span, text, old, replacement);
        return Released(CallText("@fors_text_replace", TypeSymbol.String, text,
          $"ptr {old.Ir}, ptr {replacement.Ir}"), text, old, replacement);
      case ("std.strings.upper" or "std.strings.lower", [var text]):
        return Released(CallText("@fors_text_case", TypeSymbol.String, text,
          $"i64 {(name == "std.strings.upper" ? 0 : 1)}"), text);
      case ("std.strings.index_of", [var text, var part]):
      {
        var at = Released(CallText("@fors_text_index_of", TypeSymbol.Int, text, $"ptr {part.Ir}"), text, part);
        var found = Temp();
        Emit($"{found} = icmp sge i64 {at.Ir}, 0");
        var type = (OptionalTypeSymbol)TypeSymbol.Optional(TypeSymbol.Int);
        return Branch(found, type, () => at, () => new V(Zero(type), type), span);
      }
      case ("std.strings.count", [var text, var part]):
        FailIfEmpty(part, "the text to count can't be empty", span, text, part);
        return Released(CallText("@fors_text_count", TypeSymbol.Int, text, $"ptr {part.Ir}"), text, part);
      case ("std.strings.ints", [var text]):
      {
        var failed = Alloca("ptr", "failed");
        Emit($"store ptr null, ptr {failed}");
        var numbers = CallText("@fors_text_ints", new ListTypeSymbol(TypeSymbol.Int), text,
          $"ptr {Desc(TypeSymbol.Int)}, ptr {failed}");
        var number = Temp();
        Emit($"{number} = load ptr, ptr {failed}");
        var tooLarge = Temp();
        Emit($"{tooLarge} = icmp ne ptr {number}, null");
        FailWithIf(tooLarge, b =>
        {
          Emit($"call void @fors_write_text(ptr {b}, ptr {number})");
          WriteBytes(b, " is too large for an int");
        }, span, numbers, text, new V(number, TypeSymbol.String));
        return Released(numbers, text);
      }
      case ("std.strings.is_digit" or "std.strings.is_letter" or "std.strings.is_space", [var text]):
      {
        var which = name switch { "std.strings.is_digit" => 0, "std.strings.is_letter" => 1, _ => 2 };
        return Released(CallText("@fors_text_is", TypeSymbol.Bool, text, $"i64 {which}"), text);
      }
      case ("std.strings.code", [var text]):
      {
        var code = CallText("@fors_text_code", TypeSymbol.Int, text, null);
        var notOne = Temp();
        Emit($"{notOne} = icmp slt i64 {code.Ir}, 0");
        FailWithIf(notOne, b =>
        {
          WriteBytes(b, "expected one character, found ");
          Emit($"call void @fors_write_quoted(ptr {b}, ptr {text.Ir})");
        }, span, text);
        return Released(code, text);
      }
      case ("std.strings.from_code", [var code]):
      {
        var made = Temp();
        Emit($"{made} = call ptr @fors_text_from_code(i64 {code.Ir})");
        var invalid = Temp();
        Emit($"{invalid} = icmp eq ptr {made}, null");
        FailWithIf(invalid, b =>
        {
          Emit($"call void @fors_write_int(ptr {b}, i64 {code.Ir})");
          WriteBytes(b, " is not a character's code");
        }, span);
        return new V(made, TypeSymbol.String);
      }
      case ("slice", [var text, var range]) when text.Type == TypeSymbol.String && range.Type == TypeSymbol.Range:
      {
        var start = ExtractItem(range, 0);
        var negative = Temp();
        Emit($"{negative} = icmp slt i64 {start.Ir}, 0");
        FailWithIf(negative, b =>
        {
          WriteBytes(b, "a slice can't start at ");
          Emit($"call void @fors_write_int(ptr {b}, i64 {start.Ir})");
          WriteBytes(b, " (positions count from 0)");
        }, span, text);
        return Released(CallText("@fors_text_slice", TypeSymbol.String, text,
          $"i64 {start.Ir}, i64 {ExtractItem(range, 1).Ir}"), text);
      }

      // numbers from text, and between ints and floats
      case ("int", [var number]) when number.Type == TypeSymbol.Int:
        return number;
      case ("int", [var number]) when number.Type == TypeSymbol.Float:
        return FloatToInt(number, "@llvm.trunc.f64", span);
      case ("int" or "parse_int", [var text]) when text.Type == TypeSymbol.String:
        return Parsed(text, TypeSymbol.Int, "i64", "@fors_text_parse_int", "int", name == "parse_int",
          resultType, span);
      case ("float" or "parse_float", [var text]) when text.Type == TypeSymbol.String:
        return Parsed(text, TypeSymbol.Float, "double", "@fors_text_parse_float", "float", name == "parse_float",
          resultType, span);

      // std.floats
      case ("std.floats.sqrt" or "std.floats.exp" or "std.floats.ln" or "std.floats.log10" or "std.floats.log2"
        or "std.floats.sin" or "std.floats.cos", [var number]):
      {
        var function = name[11..] == "ln" ? "log" : name[11..];
        var value = Temp();
        Emit($"{value} = call double @llvm.{function}.f64(double {number.Ir})");
        return new V(value, TypeSymbol.Float);
      }
      case ("std.floats.tan" or "std.floats.asin" or "std.floats.acos" or "std.floats.atan", [var number]):
      {
        var value = Temp();
        Emit($"{value} = call double @{name[11..]}(double {number.Ir})");
        return new V(value, TypeSymbol.Float);
      }
      case ("std.floats.atan2", [var y, var x]):
      {
        var value = Temp();
        Emit($"{value} = call double @atan2(double {y.Ir}, double {x.Ir})");
        return new V(value, TypeSymbol.Float);
      }
      case ("std.floats.format", [var number, var decimals]):
      {
        var below = Temp();
        Emit($"{below} = icmp slt i64 {decimals.Ir}, 0");
        var above = Temp();
        Emit($"{above} = icmp sgt i64 {decimals.Ir}, 100");
        var outside = Temp();
        Emit($"{outside} = or i1 {below}, {above}");
        FailWithIf(outside, b =>
        {
          WriteBytes(b, "can't show ");
          Emit($"call void @fors_write_int(ptr {b}, i64 {decimals.Ir})");
          WriteBytes(b, " decimals (0 to 100)");
        }, span);
        var text = Temp();
        Emit($"{text} = call ptr @fors_float_format(double {number.Ir}, i64 {decimals.Ir})");
        return new V(text, TypeSymbol.String);
      }
      // Gauss's sum in 128 bits, so only a sum past 64 bits is an overflow
      case ("std.math.sum_range", [var numbers]):
      {
        var start = Temp();
        Emit($"{start} = extractvalue {{ i64, i64 }} {numbers.Ir}, 0");
        var end = Temp();
        Emit($"{end} = extractvalue {{ i64, i64 }} {numbers.Ir}, 1");
        var empty = Temp();
        Emit($"{empty} = icmp sle i64 {end}, {start}");
        var wideStart = Temp();
        Emit($"{wideStart} = sext i64 {start} to i128");
        var wideEnd = Temp();
        Emit($"{wideEnd} = sext i64 {end} to i128");
        var count = Temp();
        Emit($"{count} = sub i128 {wideEnd}, {wideStart}");
        var ends = Temp();
        Emit($"{ends} = add i128 {wideStart}, {wideEnd}");
        var pair = Temp();
        Emit($"{pair} = sub i128 {ends}, 1");
        var product = Temp();
        Emit($"{product} = mul i128 {count}, {pair}");
        var sum = Temp();
        Emit($"{sum} = sdiv i128 {product}, 2");
        var total = Temp();
        Emit($"{total} = select i1 {empty}, i128 0, i128 {sum}");
        var low = Temp();
        Emit($"{low} = icmp slt i128 {total}, -9223372036854775808");
        var high = Temp();
        Emit($"{high} = icmp sgt i128 {total}, 9223372036854775807");
        var overflow = Temp();
        Emit($"{overflow} = or i1 {low}, {high}");
        FailWithIf(overflow, b => WriteBytes(b, "integer overflow"), span);
        var result = Temp();
        Emit($"{result} = trunc i128 {total} to i64");
        return new V(result, TypeSymbol.Int);
      }
      case ("std.floats.pow", [var number, var exponent]):
      {
        var value = Temp();
        Emit($"{value} = call double @llvm.pow.f64(double {number.Ir}, double {exponent.Ir})");
        return new V(value, TypeSymbol.Float);
      }
      // std.bits, each one instruction; a shift past 63 places is checked,
      // since LLVM leaves it undefined
      case ("std.bits.and" or "std.bits.or" or "std.bits.xor", [var left, var right]):
      {
        var value = Temp();
        Emit($"{value} = {name[9..]} i64 {left.Ir}, {right.Ir}");
        return new V(value, TypeSymbol.Int);
      }
      case ("std.bits.not", [var number]):
      {
        var value = Temp();
        Emit($"{value} = xor i64 {number.Ir}, -1");
        return new V(value, TypeSymbol.Int);
      }
      case ("std.bits.shift_left" or "std.bits.shift_right" or "std.bits.shift_right_signed", [var number, var by]):
      {
        var outside = Temp();
        Emit($"{outside} = icmp ugt i64 {by.Ir}, 63");
        FailWithIf(outside, b =>
        {
          WriteBytes(b, "can't shift by ");
          Emit($"call void @fors_write_int(ptr {b}, i64 {by.Ir})");
          WriteBytes(b, " places (from 0 to 63)");
        }, span);
        var operation = name switch
        {
          "std.bits.shift_left" => "shl",
          "std.bits.shift_right" => "lshr",
          _ => "ashr",
        };
        var value = Temp();
        Emit($"{value} = {operation} i64 {number.Ir}, {by.Ir}");
        return new V(value, TypeSymbol.Int);
      }
      case ("std.bits.count_ones", [var number]):
      {
        var value = Temp();
        Emit($"{value} = call i64 @llvm.ctpop.i64(i64 {number.Ir})");
        return new V(value, TypeSymbol.Int);
      }
      case ("std.floats.pi", []):
        return new V($"0x{BitConverter.DoubleToInt64Bits(Math.PI):X16}", TypeSymbol.Float);
      case ("std.floats.e", []):
        return new V($"0x{BitConverter.DoubleToInt64Bits(Math.E):X16}", TypeSymbol.Float);
      case ("std.floats.floor" or "std.floats.ceil" or "std.floats.round", [var number]):
        return FloatToInt(number, $"@llvm.{name[11..]}.f64", span);
      case ("std.floats.is_nan", [var number]):
      {
        var value = Temp();
        Emit($"{value} = fcmp uno double {number.Ir}, {number.Ir}");
        return new V(value, TypeSymbol.Bool);
      }
      case ("std.floats.is_finite", [var number]):
      {
        var difference = Temp();
        Emit($"{difference} = fsub double {number.Ir}, {number.Ir}");
        var value = Temp();
        Emit($"{value} = fcmp ord double {difference}, 0.0");
        return new V(value, TypeSymbol.Bool);
      }

      // Number's zero, for the int or float it is asked for
      case ("zero", []) when resultType == TypeSymbol.Int:
        return new V("0", TypeSymbol.Int);
      case ("zero", []) when resultType == TypeSymbol.Float:
        return new V("0.0", TypeSymbol.Float);

      // output and stopping
      case ("write", [var written]):
      {
        var text = AsText(written);
        Emit($"call void @fors_write_out(ptr {text.Ir})");
        Release(text);
        return V.None;
      }
      case ("dbg", [var value]):
      {
        // `line:column: value`, at the end of the call, to stderr
        // (in the library's code, or as a value, the program's call)
        var (line, column) = EndPosition(e.Span);
        var builder = Temp();
        Emit($"{builder} = call ptr @fors_builder_new()");
        Emit($"call void @fors_write_int(ptr {builder}, i64 {line})");
        WriteBytes(builder, ":");
        Emit($"call void @fors_write_int(ptr {builder}, i64 {column})");
        WriteBytes(builder, ": ");
        Write(builder, value);
        var shown = Temp();
        Emit($"{shown} = call ptr @fors_builder_finish(ptr {builder})");
        Emit($"call void @fors_print_error(ptr {shown})");
        Emit($"call void @fors_text_release(ptr {shown})");
        return value;
      }
      case ("exit", [var code]):
      {
        // what an operating system takes, as on the VM
        var tooLow = Temp();
        Emit($"{tooLow} = icmp slt i64 {code.Ir}, -2147483648");
        var tooHigh = Temp();
        Emit($"{tooHigh} = icmp sgt i64 {code.Ir}, 2147483647");
        var outside = Temp();
        Emit($"{outside} = or i1 {tooLow}, {tooHigh}");
        FailWithIf(outside, b =>
        {
          WriteBytes(b, "an exit code must fit in 32 bits, found ");
          Write(b, code);
        }, span);
        Emit($"call void @fors_exit(i64 {code.Ir})");
        Terminate("unreachable");
        return V.Never;
      }
      case ("assert", [var condition]):
        FailWithIf(Not(condition.Ir), b => WriteBytes(b, "assert failed"), span);
        return V.None;
    }

    return null;
  }

  // A call of a text function taking the value first; `rest` are the other
  // arguments as LLVM writes them.
  private V CallText(string function, TypeSymbol type, V first, string? rest)
  {
    var value = Temp();
    var arguments = rest is null ? $"ptr {first.Ir}" : $"ptr {first.Ir}, {rest}";
    Emit($"{value} = call {Ir(type)} {function}({arguments})");
    return new V(value, type);
  }

  // The result, with the arguments it borrowed released.
  private V Released(V result, params V[] arguments)
  {
    foreach (var argument in arguments)
    {
      Release(argument);
    }

    return result;
  }

  private void FailIfEmpty(V text, string message, Span span, params V[] holding)
  {
    var length = Temp();
    Emit($"{length} = call i64 @fors_text_length(ptr {text.Ir})");
    var empty = Temp();
    Emit($"{empty} = icmp eq i64 {length}, 0");
    FailIf(empty, message, span, holding);
  }

  // A runtime error, when the condition holds, with a message written by
  // `write` into a builder; `holding`, the values the code holds then, are
  // released inside a recover, where the error returns.
  private void FailWithIf(string condition, Action<string> write, Span span, params V[] holding)
  {
    var fail = NewLabel("fail");
    var ok = NewLabel("ok");
    Terminate($"br i1 {condition}, label %{fail}, label %{ok}");
    StartBlock(fail);
    var builder = Temp();
    Emit($"{builder} = call ptr @fors_builder_new()");
    write(builder);
    var message = Temp();
    Emit($"{message} = call ptr @fors_builder_finish(ptr {builder})");
    FailWith(message, span, holding);
    StartBlock(ok);
  }

  // A float as an int after rounding it (trunc, floor, ceil or round): an
  // error for nan, an infinity or a number past 64 bits.
  private V FloatToInt(V number, string rounding, Span span)
  {
    var rounded = Temp();
    Emit($"{rounded} = call double {rounding}(double {number.Ir})");
    var above = Temp();
    Emit($"{above} = fcmp oge double {rounded}, -9.223372036854775808e18");
    var below = Temp();
    Emit($"{below} = fcmp olt double {rounded}, 9.223372036854775808e18");
    var fits = Temp();
    Emit($"{fits} = and i1 {above}, {below}");
    FailWithIf(Not(fits), b =>
    {
      WriteBytes(b, "can't convert ");
      Emit($"call void @fors_write_float(ptr {b}, double {number.Ir})");
      WriteBytes(b, " to int");
    }, span);
    var value = Temp();
    Emit($"{value} = fptosi double {rounded} to i64");
    return new V(value, TypeSymbol.Int);
  }

  // A number read from text: an error when it isn't one, or for
  // `parse_int` and `parse_float`, an Ok or an Err saying why.
  private V Parsed(V text, TypeSymbol type, string ir, string parse, string what, bool asResult,
    TypeSymbol? resultType, Span span)
  {
    var slot = Alloca(ir, "number");
    var ok = Temp();
    Emit($"{ok} = call zeroext i1 {parse}(ptr {text.Ir}, ptr {slot})");
    void WriteMessage(string b)
    {
      WriteBytes(b, "can't convert \"");
      Emit($"call void @fors_write_text(ptr {b}, ptr {text.Ir})");
      WriteBytes(b, $"\" to {what}");
    }

    if (!asResult || resultType is not EnumTypeSymbol result || !IsResult(result))
    {
      FailWithIf(Not(ok), WriteMessage, span, text);
      var number = Temp();
      Emit($"{number} = load {ir}, ptr {slot}");
      Release(text);
      return new V(number, type);
    }

    var made = Branch(ok, result, () =>
    {
      var number = Temp();
      Emit($"{number} = load {ir}, ptr {slot}");
      return MakeCase(result, result.Definition.Cases[0], [new V(number, type)]);
    }, () =>
    {
      var builder = Temp();
      Emit($"{builder} = call ptr @fors_builder_new()");
      WriteMessage(builder);
      var message = Temp();
      Emit($"{message} = call ptr @fors_builder_finish(ptr {builder})");
      return MakeCase(result, result.Definition.Cases[1], [new V(message, TypeSymbol.String)]);
    }, span);
    Release(text);
    return made;
  }
}
