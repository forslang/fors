using System.Diagnostics;
using Fors.Bytecode;

namespace Fors.Runtime;

internal class VirtualMachine
{
  internal const int StackSize = 65_536;

  private record struct CallFrame(Chunk Chunk, int Ip, int Base);

  private Chunk _chunk;

  private int _base;

  private readonly TextWriter _writer;

  private readonly TextWriter _debug;

  private readonly Value[] _stack = new Value[StackSize];

  private readonly Value[] _globals;

  private readonly Stack<CallFrame> _frames = new();

  private int _top;

  private int _ip;

  // The top-level chunk's, kept since _chunk changes with every call.
  private readonly string? _projectFolder;

  // The top-level chunk, where the trace's column widths are measured from.
  private readonly Chunk _program;

  private TraceLayout? _traceLayout;

  private readonly TextReader? _input;

  private readonly IReadOnlyList<string> _arguments;

  public VirtualMachine(Chunk chunk, TextWriter writer, TextWriter? debug = null, TextReader? input = null,
    IReadOnlyList<string>? arguments = null)
  {
    _input = input;
    _arguments = arguments ?? [];
    _chunk = chunk;
    _program = chunk;
    _projectFolder = chunk.ProjectFolder;
    _writer = writer;
    _debug = debug ?? writer;
    _globals = new Value[chunk.GlobalCount];

    for (var i = 0; i < Builtins.Functions.Count; i++)
    {
      _globals[i] = Value.NativeFunction(Builtins.Functions[i]);
    }
  }

  // The code `exit` stopped the program with; null when it ran to its end.
  public int? ExitCode { get; private set; }

  // Arithmetic on two floats, the top two values: IEEE's, so it never
  // fails; dividing by zero gives inf, or nan for 0.0 / 0.0.
  private void PushFloatArithmetic(OpCode op)
  {
    var b = Pop().AsFloat;
    var a = Pop().AsFloat;
    Push(Value.Float(op switch
    {
      OpCode.Add => a + b,
      OpCode.Subtract => a - b,
      OpCode.Multiply => a * b,
      OpCode.Divide => a / b,
      OpCode.Remainder => a % b,
      _ => throw new UnreachableException("unhandled opcode"),
    }));
  }

  // Under the invariant culture, so numbers in messages are written the
  // same everywhere (a Swedish one writes a minus as U+2212).
  public Diagnostic? Run()
  {
    var culture = System.Globalization.CultureInfo.CurrentCulture;
    System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
    try
    {
      return RunInvariant();
    }
    finally
    {
      System.Globalization.CultureInfo.CurrentCulture = culture;
    }
  }

  private Diagnostic? RunInvariant()
  {
    try
    {
      _ip = 0;
      while (_ip < _chunk.Instructions.Count)
      {
        var next = _ip + 1;
        var instruction = _chunk.Instructions[_ip];
        switch (instruction.Op)
        {
          case OpCode.Constant:
            Push(_chunk.Constants[instruction.Operand]);
            break;
          case OpCode.Add:
          case OpCode.Subtract:
          case OpCode.Multiply:
          {
            if (_top >= 2 && _stack[_top - 2].IsFloat)
            {
              PushFloatArithmetic(instruction.Op);
              break;
            }

            var b = Pop().AsInt;
            var a = Pop().AsInt;
            Push(Value.Int(instruction.Op switch
            {
              OpCode.Add => checked(a + b),
              OpCode.Subtract => checked(a - b),
              _ => checked(a * b),
            }));
            break;
          }
          case OpCode.Divide:
          case OpCode.Remainder:
          {
            if (_top >= 2 && _stack[_top - 2].IsFloat)
            {
              PushFloatArithmetic(instruction.Op);
              break;
            }

            var b = Pop().AsInt;
            var a = Pop().AsInt;
            Push(Value.Int(instruction.Op switch
            {
              OpCode.Divide => a / b,
              OpCode.Remainder => a % b,
              _ => throw new UnreachableException("unhandled opcode"),
            }));
            break;
          }
          case OpCode.Concat:
          {
            var b = Pop();
            var a = Pop();

            if (a.IsString)
            {
              Push(Value.String(a.AsString + b.AsString));
            }
            else if (a.IsList)
            {
              Push(Value.Append(a, b.AsList));
            }
            else
            {
              throw new RuntimeError($"expected string or list, found {a.Kind.Name()}");
            }

            break;
          }
          case OpCode.Equal:
          case OpCode.NotEqual:
          {
            var b = Pop();
            var a = Pop();
            Push(Value.Bool(instruction.Op == OpCode.Equal ? a == b : a != b));
            break;
          }
          case OpCode.Less:
          case OpCode.LessEqual:
          case OpCode.Greater:
          case OpCode.GreaterEqual:
          {
            if (_top >= 2 && _stack[_top - 2].IsFloat)
            {
              var y = Pop().AsFloat;
              var order = Floats.Compare(Pop().AsFloat, y);
              Push(Value.Bool(instruction.Op switch
              {
                OpCode.Less => order < 0,
                OpCode.LessEqual => order <= 0,
                OpCode.Greater => order > 0,
                _ => order >= 0,
              }));
              break;
            }

            // anything else Ordered: strings, tuples, lists, derived structs
            if (_top >= 2 && !_stack[_top - 2].IsInt)
            {
              var y = Pop();
              var order = Natives.Lists.Compare(Pop(), y);
              Push(Value.Bool(instruction.Op switch
              {
                OpCode.Less => order < 0,
                OpCode.LessEqual => order <= 0,
                OpCode.Greater => order > 0,
                _ => order >= 0,
              }));
              break;
            }

            var b = Pop().AsInt;
            var a = Pop().AsInt;
            Push(Value.Bool(instruction.Op switch
            {
              OpCode.Less => a < b,
              OpCode.LessEqual => a <= b,
              OpCode.Greater => a > b,
              OpCode.GreaterEqual => a >= b,
              _ => throw new UnreachableException("unhandled opcode"),
            }));
            break;
          }
          case OpCode.Negate:
          case OpCode.Not:
          {
            var a = Pop();
            Push(instruction.Op switch
            {
              OpCode.Negate => a.IsFloat ? Value.Float(-a.AsFloat) : Value.Int(checked(-a.AsInt)),
              OpCode.Not => Value.Bool(!a.AsBool),
              _ => throw new UnreachableException("unhandled opcode"),
            });
            break;
          }
          case OpCode.Jump:
            next = instruction.Operand;
            break;
          case OpCode.JumpIfFalse:
          {
            if (!Pop().AsBool)
            {
              next = instruction.Operand;
            }

            break;
          }
          case OpCode.JumpIfNone:
            if (_stack[_top - 1].IsNone)
            {
              next = instruction.Operand;
            }

            break;
          case OpCode.JumpIfNotNone:
          {
            if (_stack[_top - 1].IsNone)
            {
              _ = Pop();
            }
            else
            {
              next = instruction.Operand;
            }

            break;
          }
          case OpCode.Pop:
            _ = Pop();
            break;
          case OpCode.GetGlobal:
            Push(_globals[instruction.Operand]);
            break;
          case OpCode.SetGlobal:
            _globals[instruction.Operand] = Pop();
            break;
          case OpCode.GetLocal:
            Push(_stack[_base + instruction.Operand]);
            break;
          case OpCode.SetLocal:
            _stack[_base + instruction.Operand] = Pop();
            break;
          case OpCode.PopUnder:
          {
            var value = Pop();
            for (var i = 0; i < instruction.Operand; i++)
            {
              _ = Pop();
            }

            Push(value);
            break;
          }
          case OpCode.MakeList:
          {
            var list = instruction.Operand > 0 ? new Value[instruction.Operand] : [];
            for (var i = instruction.Operand - 1; i >= 0; i--)
            {
              list[i] = Pop();
            }

            Push(Value.List(list));
            break;
          }
          case OpCode.MakeMap:
          {
            if (instruction.Operand == 0)
            {
              Push(Value.EmptyMap);
              break;
            }

            var builder = Value.EmptyMap.AsMap.ToBuilder();
            for (var i = instruction.Operand - 1; i >= 0; i--)
            {
              var value = Pop();
              var key = Pop();
              MapKeyComparer.EnsureKey(key);

              if (!builder.TryAdd(key, value))
              {
                throw new RuntimeError($"duplicate key {Value.QuotedIfString(key)} in map literal");
              }
            }

            Push(Value.Map(builder.ToImmutable()));
            break;
          }
          case OpCode.MakeRange:
          {
            var inclusive = instruction.Operand != 0;
            var end = Pop().AsInt;
            var start = Pop().AsInt;
            Push(Value.Range(start, inclusive ? checked(end + 1) : end));
            break;
          }
          case OpCode.NewBuffer:
            Push(Value.Buffer());
            break;
          case OpCode.Length:
          {
            var v = Pop();
            if (v.IsList)
            {
              Push(Value.Int(v.AsList.Length));
            }
            else if (v.IsRange)
            {
              var r = v.AsRange;
              Push(Value.Int(Math.Max(0, checked(r.End - r.Start))));
            }
            else
            {
              throw new RuntimeError($"expected list or range, found {v.Kind.Name()}");
            }

            break;
          }
          case OpCode.ForNext:
          {
            // the loop's hidden slots, the iterable and the index, lie right
            // under its buffer on top of the stack
            var iterable = _stack[_top - 3];
            var index = _stack[_top - 2].AsInt;
            Value item;
            if (iterable.IsSet)
            {
              // A set's items in their order, taken once: the hidden slot
              // holds the list from then on.
              iterable = Value.List([.. iterable.AsSet]);
              _stack[_top - 3] = iterable;
            }

            if (iterable.IsList)
            {
              var list = iterable.AsList;
              if (index >= list.Length)
              {
                next = instruction.Operand;
                break;
              }

              item = list[(int)index];
            }
            else if (iterable.IsRange)
            {
              var r = iterable.AsRange;
              if (index >= Math.Max(0, checked(r.End - r.Start)))
              {
                next = instruction.Operand;
                break;
              }

              item = Value.Int(r.Start + index);
            }
            else
            {
              throw new RuntimeError($"expected list, range or set, found {iterable.Kind.Name()}");
            }

            _stack[_top - 2] = Value.Int(index + 1);
            Push(item);
            break;
          }
          case OpCode.FinishList:
            Push(Value.List([.. Pop().AsBuffer]));
            break;
          case OpCode.GetItem:
          {
            var i = Pop().AsInt;
            var v = Pop();
            if (v.IsList)
            {
              Push(v.AsList[(int)i]);
            }
            else if (v.IsRange)
            {
              var r = v.AsRange;
              Push(Value.Int(checked(r.Start + i)));
            }
            else
            {
              throw new RuntimeError($"expected list or range, found {v.Kind.Name()}");
            }

            break;
          }
          case OpCode.Append:
          {
            var v = Pop();
            if (!v.IsNone)
            {
              _stack[_base + instruction.Operand].AsBuffer.Add(v);
            }

            break;
          }
          case OpCode.Call:
          {
            var argCount = instruction.Operand;
            var calleeSlot = _top - argCount - 1;
            var callee = _stack[calleeSlot];
            var isNativeFunc = callee.IsNativeFunction;
            if (isNativeFunc)
            {
              var nativeFn = callee.AsNativeFunction;
              AssertArity(nativeFn.FullPath, nativeFn.Arity, argCount);

              var args = _stack[(calleeSlot + 1).._top];
              var result = nativeFn.Implementation(new NativeContext(_writer, _debug, ErrorSpan(), _projectFolder, _input, _arguments), args);
              _top = calleeSlot;
              Push(result);
              break;
            }

            var fn = callee.AsFunction;
            AssertArity(fn.Name, fn.Arity, argCount);

            _frames.Push(new CallFrame(_chunk, _ip + 1, _base));
            _chunk = fn.Chunk;
            _base = calleeSlot;
            next = 0;

            break;
          }
          case OpCode.TailCall:
          {
            var argCount = instruction.Operand;
            var calleeSlot = _top - argCount - 1;
            var callee = _stack[calleeSlot];
            if (callee.IsNativeFunction)
            {
              // A native has no frame to reuse: call it, then return its
              // value as Return does.
              var nativeFn = callee.AsNativeFunction;
              AssertArity(nativeFn.FullPath, nativeFn.Arity, argCount);
              var args = _stack[(calleeSlot + 1).._top];
              var result = nativeFn.Implementation(
                new NativeContext(_writer, _debug, ErrorSpan(), _projectFolder, _input, _arguments), args);
              _top = _base;
              Push(result);
              var frame = _frames.Pop();
              _chunk = frame.Chunk;
              _base = frame.Base;
              next = frame.Ip;
              break;
            }

            var fn = callee.AsFunction;
            AssertArity(fn.Name, fn.Arity, argCount);

            // The callee and its arguments move down to the frame's start,
            // so the caller's frame, locals and all, is gone.
            Array.Copy(_stack, calleeSlot, _stack, _base, argCount + 1);
            _top = _base + argCount + 1;
            _chunk = fn.Chunk;
            next = 0;
            break;
          }
          case OpCode.Interpolate:
          {
            // Each part as print shows it, so strings as they are.
            var parts = new string[instruction.Operand];
            for (var i = parts.Length - 1; i >= 0; i--)
            {
              parts[i] = Pop().ToString();
            }

            Push(Value.String(string.Concat(parts)));
            break;
          }
          case OpCode.MakeStruct:
          {
            var values = new Value[instruction.Operand];
            for (var i = values.Length - 1; i >= 0; i--)
            {
              values[i] = Pop();
            }

            var creation = Pop().AsStructCreation;
            var fields = new Value[creation.Shape.FieldNames.Count];
            for (var i = 0; i < values.Length; i++)
            {
              fields[creation.Slots[i]] = values[i];
            }

            Push(Value.Struct(creation.Shape, fields));
            break;
          }
          case OpCode.MakeVariant:
          {
            var values = new Value[instruction.Operand];
            for (var i = values.Length - 1; i >= 0; i--)
            {
              values[i] = Pop();
            }

            Push(Value.Variant(Pop().AsEnumCase, values));
            break;
          }
          case OpCode.IsCase:
          {
            var value = Pop();
            var shape = _chunk.Constants[instruction.Operand].AsEnumCase;
            Push(Value.Bool(value.IsVariant && value.AsVariant.Shape.IsSameCase(shape)));
            break;
          }
          case OpCode.GetCaseValue:
          {
            var values = Pop().AsVariant.Values;
            Push((uint)instruction.Operand < (uint)values.Count
              ? values[instruction.Operand]
              : throw new UnreachableException($"case value {instruction.Operand} is out of range"));
            break;
          }
          case OpCode.NoMatch:
            throw new RuntimeError($"no arm of the match fits {Value.QuotedIfString(Pop())}");
          case OpCode.MakeTuple:
          {
            var items = new Value[instruction.Operand];
            for (var i = instruction.Operand - 1; i >= 0; i--)
            {
              items[i] = Pop();
            }

            Push(Value.Tuple(items));
            break;
          }
          case OpCode.GetTupleItem:
          {
            // A value the checker couldn't type may be another kind, or a
            // tuple of another length.
            var items = Pop().AsTuple;
            Push((uint)instruction.Operand < (uint)items.Length
              ? items[instruction.Operand]
              : throw new RuntimeError($"a tuple of {items.Length} items has no item {instruction.Operand}"));
            break;
          }
          case OpCode.Trace:
          {
            _traceLayout ??= TraceLayout.Measure(_program);
            _debug.Write(_traceLayout.Line(_chunk.Spans[_ip].Start, _chunk.Constants[instruction.Operand].AsString,
              _stack[_top - 1]));
            break;
          }
          case OpCode.GetField:
          {
            var target = Pop().AsStruct;
            var name = _chunk.Constants[instruction.Operand].AsString;
            var index = target.Shape.IndexOf(name);
            Push(index < 0 ? throw new RuntimeError($"{target.Shape.Name} has no field '{name}'") : target.Fields[index]);
            break;
          }
          case OpCode.SetField:
          {
            var value = Pop();
            var target = Pop().AsStruct;
            var name = _chunk.Constants[instruction.Operand].AsString;
            var index = target.Shape.IndexOf(name);
            if (index < 0)
            {
              throw new RuntimeError($"{target.Shape.Name} has no field '{name}'");
            }

            var fields = target.CopyFields();
            fields[index] = value;
            Push(Value.Struct(target.Shape, fields));
            break;
          }
          case OpCode.GetCapture:
          {
            var captures = _stack[_base].AsFunction.Captures;
            if (instruction.Operand >= captures.Count)
            {
              throw new UnreachableException($"capture {instruction.Operand} of {captures.Count}");
            }

            Push(captures[instruction.Operand]);
            break;
          }
          case OpCode.MakeClosure:
          {
            var captures = new Value[instruction.Operand];
            for (var i = captures.Length - 1; i >= 0; i--)
            {
              captures[i] = Pop();
            }

            var function = Pop().AsFunction;
            Push(Value.Function(function.WithCaptures(captures)));
            break;
          }
          case OpCode.Return:
          {
            var result = Pop();
            _top = _base;
            Push(result);
            var frame = _frames.Pop();
            _chunk = frame.Chunk;
            _base = frame.Base;
            next = frame.Ip;
            break;
          }
          default:
            throw new UnreachableException($"unhandled opcode: {instruction.Op}");
        }

        _ip = next;
      }

      return null;
    }
    catch (RuntimeError ex)
    {
      return new Diagnostic(ex.Message, ErrorSpan());
    }

    catch (ProgramExit exit)
    {
      ExitCode = exit.Code;
      return null;
    }

    catch (OverflowException)
    {
      return new Diagnostic("integer overflow", ErrorSpan());
    }

    catch (DivideByZeroException)
    {
      return new Diagnostic("division by zero", ErrorSpan());
    }

    catch (OutOfMemoryException)
    {
      return new Diagnostic("out of memory", ErrorSpan());
    }

    catch (InsufficientExecutionStackException)
    {
      return new Diagnostic("a value is nested too deeply for this thread's stack", ErrorSpan());
    }
  }

  // Where an error is reported: the current instruction, or, inside a
  // standard library function, whose instructions carry no place in the
  // program (Span.Hidden), the call that led into it from the program.
  private Span ErrorSpan()
  {
    var span = _chunk.Spans[_ip];
    if (!span.IsHidden)
    {
      return span;
    }

    foreach (var frame in _frames)
    {
      var call = frame.Chunk.Spans[frame.Ip - 1];
      if (!call.IsHidden)
      {
        return call;
      }
    }

    return span;
  }

  private void Push(Value value)
  {
    if (_top >= _stack.Length)
    {
      throw new RuntimeError("stack overflow");
    }

    _stack[_top++] = value;
  }

  private Value Pop()
  {
    if (_top == 0)
    {
      throw new UnreachableException("stack underflow");
    }

    _top--;
    return _stack[_top];
  }

  private static void AssertArity(string name, int arity, int argCount)
  {
    if (argCount == arity)
    {
      return;
    }

    var argStr = arity == 1 ? "argument" : "arguments";
    throw new RuntimeError($"'{name}' takes {arity} {argStr}, got {argCount}");
  }
}
