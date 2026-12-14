using System.Diagnostics;
using Fors.Bytecode;

namespace Fors.Runtime;

internal class VirtualMachine
{
  internal const int StackSize = 65_536;

  // A task's own VM gets a smaller stack, since each task has one.
  internal const int TaskStackSize = 16_384;

  // A function running: its chunk, and, once it has called another, where
  // it goes on and its base. The chunk is written once, when the function
  // is entered, so a call writes one reference (which the garbage collector
  // has to note) and a return none.
  private record struct CallFrame(Chunk Chunk, int Ip, int Base);

  private int _base;

  private readonly TextWriter _writer;

  private readonly TextWriter _debug;

  private readonly Value[] _stack;

  private readonly Value[] _globals;

  // The running functions' frames, the top level's first and the current
  // one at _frameCount; those below it are its callers. Each call's callee
  // takes a stack slot, so there are never more calls than slots.
  private readonly CallFrame[] _frames;

  private int _frameCount;

  // The current function's chunk; RunInvariant keeps its instructions and
  // constants in locals (see Chunk.Code).
  private Chunk CurrentChunk => _frames[_frameCount].Chunk;

  private int _top;

  private int _ip;

  // The top-level chunk's, kept since the current chunk changes with every
  // call.
  private readonly string? _projectFolder;

  // The top-level chunk, where the trace's column widths are measured from.
  private readonly Chunk _program;

  private TraceLayout? _traceLayout;

  private readonly TextReader? _input;

  private readonly IReadOnlyList<string> _arguments;

  private readonly NativeContext _nativeContext;

  private readonly IReadOnlyDictionary<string, string>? _environment;

  public VirtualMachine(Chunk chunk, TextWriter writer, TextWriter? debug = null, TextReader? input = null,
    IReadOnlyList<string>? arguments = null, IReadOnlyDictionary<string, string>? environment = null)
  {
    _input = input;
    _environment = environment;
    _arguments = arguments ?? [];
    _stack = new Value[StackSize];
    _frames = new CallFrame[StackSize + 1];
    _frames[0] = new CallFrame(chunk, 0, 0);
    _program = chunk;
    _projectFolder = chunk.ProjectFolder;
    _writer = writer;
    _debug = debug ?? writer;
    _globals = new Value[chunk.GlobalCount];
    _orders = [];
    _nativeContext = new NativeContext(_writer, _debug, ErrorSpan, _projectFolder, _input, _arguments,
      CallFunction, Recover, () => Tasks)
    {
      SourcePath = _program.SourcePath,
      Configuration = _program.Configuration,
      Environment = _environment,
    };

    for (var i = 0; i < Builtins.Functions.Count; i++)
    {
      _globals[i] = Value.NativeFunction(Builtins.Functions[i]);
    }
  }

  // A task's VM: the program's globals, orders and output shared with the
  // VM that started it (only one task runs at a time, see Scheduler), and a
  // stack of its own. `started` is where the task was started, where an
  // error in the standard library's code with nothing of the program's
  // around it is reported.
  private VirtualMachine(VirtualMachine parent, TaskState task, Span started)
  {
    _input = parent._input;
    _arguments = parent._arguments;
    _environment = parent._environment;
    _stack = new Value[TaskStackSize];
    _frames = new CallFrame[TaskStackSize + 1];
    _frames[0] = new CallFrame(StopChunk, 0, 0);
    _program = parent._program;
    _projectFolder = parent._projectFolder;
    _writer = parent._writer;
    _debug = parent._debug;
    _globals = parent._globals;
    _orders = parent._orders;
    _started = started;
    _tasks = new TaskRuntime(parent.Tasks.Scheduler, task, this);
    StatementHook = parent.StatementHook;
    _nativeContext = new NativeContext(_writer, _debug, ErrorSpan, _projectFolder, _input, _arguments,
      CallFunction, Recover, () => Tasks)
    {
      SourcePath = _program.SourcePath,
      Configuration = _program.Configuration,
      Environment = _environment,
      Once = parent._nativeContext.Once,
    };
  }

  private readonly Span? _started;

  // For hot reload, which sets the globals of functions a reload adds.
  internal Value[] Globals => _globals;

  private TaskRuntime? _tasks;

  // std.tasks' side of this VM: made when the program first uses it.
  internal TaskRuntime Tasks => _tasks ??= TaskRuntime.ForRoot(this);

  // A VM for a task started from this one.
  internal VirtualMachine ForTask(TaskState task, Span started) => new(this, task, started);

  // Runs a task's work, under the invariant culture and with the program's
  // hand-written orders as Run does, giving its value. A runtime error
  // inside it comes out as a RuntimeError carrying its place (At), worked
  // out here while the frames it happened in are still there.
  internal Value RunTask(Value work)
  {
    System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
    HandOrders.Use(HandOrder);
    try
    {
      return RunWork(work);
    }
    finally
    {
      StatementHook?.Ended(this);
    }
  }

  private Value RunWork(Value work)
  {
    try
    {
      return CallFunction(work, []);
    }
    catch (RuntimeError ex) when (ex.At is null)
    {
      throw ex is AssertionFailure assertion
        ? new AssertionFailure(assertion.Message, assertion.Expected, assertion.Actual) { At = ErrorSpan() }
        : new RuntimeError(ex.Message) { At = ErrorSpan() };
    }
    catch (OverflowException)
    {
      throw new RuntimeError("integer overflow") { At = ErrorSpan() };
    }
    catch (DivideByZeroException)
    {
      throw new RuntimeError("division by zero") { At = ErrorSpan() };
    }
    catch (InsufficientExecutionStackException)
    {
      throw new RuntimeError("a value is nested too deeply for this thread's stack") { At = ErrorSpan() };
    }
    catch (OutOfMemoryException)
    {
      throw new RuntimeError("out of memory") { At = ErrorSpan() };
    }
  }

  // For the debugger: called at each statement of a program compiled for it
  // (see OpCode.Statement), on the thread running the program, which waits
  // while the hook does.
  public IStatementHook? StatementHook { get; set; }

  // How deep in calls the program is: 0 at the top level.
  public int Depth => _frameCount;

  // Where the instruction running is.
  public Span CurrentSpan => CurrentChunk.Spans[_ip];

  // The instruction running, as its chunk and index.
  public (Chunk Chunk, int Ip) CurrentPlace => (CurrentChunk, _ip);

  public Chunk Program => _program;

  // The functions running, the top level first: each one's chunk, the
  // instruction it is at (a caller's is its call) and its frame's base.
  public IReadOnlyList<(Chunk Chunk, int Ip, int Base)> DebugFrames()
  {
    var frames = new List<(Chunk, int, int)>();
    for (var i = 0; i <= _frameCount; i++)
    {
      var frame = _frames[i];
      frames.Add(i == _frameCount ? (frame.Chunk, _ip, _base) : (frame.Chunk, frame.Ip - 1, frame.Base));
    }

    return frames;
  }

  // A value on the stack, or none outside what is there.
  public Value StackValue(int index) => (uint)index < (uint)_top ? _stack[index] : Value.None;

  public Value Global(int slot) => (uint)slot < (uint)_globals.Length ? _globals[slot] : Value.None;

  // For the debugger: runs a function with arguments while the program is
  // paused at a statement (on the program's own thread, from the statement
  // hook), giving its value or the message of the error it stopped with.
  // Whatever happens, the program's own state is put back as it was, so it
  // goes on as if nothing had run.
  public (Value Value, string? Error) Evaluate(Value function, Value[] arguments)
  {
    var top = _top;
    var frameBase = _base;
    var ip = _ip;
    var frameCount = _frameCount;
    var frame = _frames[_frameCount];
    try
    {
      return (CallFunction(function, arguments), null);
    }
    catch (RuntimeError ex)
    {
      return (Value.None, ex.Message);
    }
    catch (TaskCancelled)
    {
      return (Value.None, "the task was cancelled");
    }
    catch (ProgramExit)
    {
      return (Value.None, "'exit' doesn't stop the program while evaluating");
    }
    catch (OverflowException)
    {
      return (Value.None, "integer overflow");
    }
    catch (DivideByZeroException)
    {
      return (Value.None, "division by zero");
    }
    catch (InsufficientExecutionStackException)
    {
      return (Value.None, "a value is nested too deeply for this thread's stack");
    }
    finally
    {
      _top = top;
      _base = frameBase;
      _ip = ip;
      _frameCount = frameCount;
      _frames[_frameCount] = frame;
    }
  }

  // std.panics.recover: calls the function as a native calls one, but a
  // runtime error inside it comes back, with its place (worked out before
  // the frames it happened in are dropped), instead of ending the program;
  // the VM is put back as it was before the call either way. `exit` still
  // exits, and running out of memory still ends the program.
  private Recovered Recover(Value function)
  {
    var top = _top;
    var frameBase = _base;
    var ip = _ip;
    var frameCount = _frameCount;
    var frame = _frames[_frameCount];
    try
    {
      return new Recovered(CallFunction(function, []), null, "", 0, 0);
    }
    catch (RuntimeError ex)
    {
      return Failed(ex.Message, ex.At);
    }
    catch (OverflowException)
    {
      return Failed("integer overflow");
    }
    catch (DivideByZeroException)
    {
      return Failed("division by zero");
    }
    catch (InsufficientExecutionStackException)
    {
      return Failed("a value is nested too deeply for this thread's stack");
    }
    finally
    {
      _top = top;
      _base = frameBase;
      _ip = ip;
      _frameCount = frameCount;
      _frames[_frameCount] = frame;
    }

    Recovered Failed(string message, Span? place = null)
    {
      // the main file as it was given, a module's in full, as native code
      // gives them
      var at = (place ?? ErrorSpan()).Start;
      var file = at.File ?? _program.SourcePath ?? "";
      return new Recovered(Value.None, message, file, at.Line, at.Column);
    }
  }

  // The failed assert that stopped the program, if one did.
  public AssertionFailure? Assertion { get; private set; }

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

  // Both of the top two values are ints, the common case of arithmetic and
  // comparisons, which the VM then does in place.
  private bool BothInts() => _top >= 2 && _stack[_top - 2].IsInt && _stack[_top - 1].IsInt;

  // Arithmetic on anything but two ints: two floats, or an error.
  private void Arithmetic(OpCode op)
  {
    if (_top >= 2 && _stack[_top - 2].IsFloat)
    {
      PushFloatArithmetic(op);
      return;
    }

    var b = Pop().AsInt;
    var a = Pop().AsInt;
    Push(Value.Int(op switch
    {
      OpCode.Add => checked(a + b),
      OpCode.Subtract => checked(a - b),
      OpCode.Multiply => checked(a * b),
      OpCode.Divide => a / b,
      OpCode.Remainder => a % b,
      _ => throw new UnreachableException("unhandled opcode"),
    }));
  }

  // A comparison of anything but two ints: floats, other ordered values, or
  // an error.
  private void Compare(OpCode op)
  {
    if (_top >= 2 && _stack[_top - 2].IsFloat)
    {
      var y = Pop().AsFloat;
      var order = Floats.Compare(Pop().AsFloat, y);
      Push(Value.Bool(op switch
      {
        OpCode.Less => order < 0,
        OpCode.LessEqual => order <= 0,
        OpCode.Greater => order > 0,
        _ => order >= 0,
      }));
      return;
    }

    // anything else Ordered: strings, tuples, lists, derived structs
    if (_top >= 2 && !_stack[_top - 2].IsInt)
    {
      var y = Pop();
      var order = Natives.Lists.Compare(Pop(), y);
      Push(Value.Bool(op switch
      {
        OpCode.Less => order < 0,
        OpCode.LessEqual => order <= 0,
        OpCode.Greater => order > 0,
        _ => order >= 0,
      }));
      return;
    }

    var b = Pop().AsInt;
    var a = Pop().AsInt;
    Push(Value.Bool(op switch
    {
      OpCode.Less => a < b,
      OpCode.LessEqual => a <= b,
      OpCode.Greater => a > b,
      OpCode.GreaterEqual => a >= b,
      _ => throw new UnreachableException("unhandled opcode"),
    }));
  }

  // Under the invariant culture, so numbers in messages are written the
  // same everywhere (a Swedish one writes a minus as U+2212), and with this
  // VM's hand-written orders where the order of values is worked out.
  public Diagnostic? Run()
  {
    var culture = System.Globalization.CultureInfo.CurrentCulture;
    System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
    var orders = HandOrders.Use(HandOrder);
    try
    {
      return RunInvariant();
    }
    finally
    {
      HandOrders.Use(orders);
      System.Globalization.CultureInfo.CurrentCulture = culture;
    }
  }

  // The orders written by hand, by the struct's or enum's name.
  private readonly Dictionary<string, Value> _orders;

  // A hand-written order's answer for two values of one struct or enum, -1,
  // 0 or 1; null when it has none.
  private int? HandOrder(Value a, Value b)
  {
    if (_orders.Count == 0)
    {
      return null;
    }

    var name = a.Kind switch
    {
      ValueKind.Struct => a.AsStruct.Shape.Name,
      ValueKind.Variant => a.AsVariant.Shape.EnumName,
      _ => null,
    };
    return name is not null && _orders.TryGetValue(name, out var compare)
      ? Math.Sign(CallFunction(compare, [a, b]).AsInt)
      : null;
  }

  private Diagnostic? RunInvariant()
  {
    try
    {
      Execute();
      return null;
    }
    catch (AssertionFailure failure)
    {
      Assertion = failure;
      return new Diagnostic(failure.Message, failure.At ?? ErrorSpan(),
        Notes: failure is { Expected: { } expected, Actual: { } actual }
          ? [$"expected: {expected}", $"actual:   {actual}"]
          : null);
    }
    catch (RuntimeError ex)
    {
      return new Diagnostic(ex.Message, ex.At ?? ErrorSpan());
    }

    catch (TaskCancelled)
    {
      return new Diagnostic("the program's main task was cancelled", ErrorSpan());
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

  // A chunk of no instructions, the frame a native's call to a Fors
  // function returns into: the loop below ends when its chunk runs out, so
  // returning into it ends the call with no check on the hot path.
  private static readonly Chunk StopChunk = new();

  // A native calling a function value (a lambda, a declared function or
  // another native) with arguments, and getting what it returns. The
  // function runs on this VM's stack above everything there now, its
  // caller being a stop frame; its errors pass out through the native, as
  // if the native had failed there.
  internal Value CallFunction(Value function, ReadOnlySpan<Value> arguments)
  {
    var savedTop = _top;
    var savedBase = _base;
    var savedIp = _ip;
    var savedFrames = _frameCount;
    var calleeSlot = _top;
    Push(function);
    foreach (var argument in arguments)
    {
      Push(argument);
    }

    if (function.IsNativeFunction)
    {
      CallNative(calleeSlot, arguments.Length);
      var value = _stack[calleeSlot];
      _top = savedTop;
      return value;
    }

    var callee = function.AsFunction;
    AssertArity(callee.Name, callee.Arity, arguments.Length);
    if (_frameCount + 2 >= _frames.Length || !System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
    {
      ThrowStackOverflow();
    }

    // The frame running the native is calling here, as for any call.
    ref var caller = ref _frames[_frameCount];
    caller.Ip = _ip + 1;
    caller.Base = _base;
    _frames[++_frameCount] = new CallFrame(StopChunk, 0, _base);
    _frames[++_frameCount].Chunk = callee.Chunk;
    _base = calleeSlot;
    Execute();

    var result = _stack[_top - 1];
    _top = savedTop;
    _base = savedBase;
    _ip = savedIp;
    _frameCount = savedFrames;
    return result;
  }

  // Runs instructions from the current frame's start until its chunk runs
  // out: the program's end, or a return into a stop frame.
  private void Execute()
  {
    {
      // The hot state lives in locals, which the JIT keeps in registers;
      // the fields are brought up to date before anything else runs (the
      // slow path below, which every instruction can fall back to) and _ip
      // before every instruction, since errors are reported from it.
      var stack = _stack;
      var globals = _globals;
      var code = _frames[_frameCount].Chunk.Code;
      var constants = _frames[_frameCount].Chunk.ConstantArray;
      var ip = 0;
      var top = _top;
      var bp = _base;
      while (ip < code.Length)
      {
        _ip = ip;
        var instruction = code[ip];
        ip++;
        switch (instruction.Op)
        {
          case OpCode.Constant:
            if (top >= stack.Length)
            {
              ThrowStackOverflow();
            }

            stack[top++] = constants[instruction.Operand];
            continue;
          case OpCode.GetLocal:
            if (top >= stack.Length)
            {
              ThrowStackOverflow();
            }

            stack[top++] = stack[bp + instruction.Operand];
            continue;
          case OpCode.SetLocal:
            if (top == 0)
            {
              ThrowStackUnderflow();
            }

            stack[bp + instruction.Operand] = stack[--top];
            continue;
          case OpCode.GetGlobal:
            if (top >= stack.Length)
            {
              ThrowStackOverflow();
            }

            stack[top++] = globals[instruction.Operand];
            continue;
          case OpCode.SetGlobal:
            if (top == 0)
            {
              ThrowStackUnderflow();
            }

            globals[instruction.Operand] = stack[--top];
            continue;
          case OpCode.Pop:
            if (top == 0)
            {
              ThrowStackUnderflow();
            }

            top--;
            continue;
          case OpCode.Jump:
            ip = instruction.Operand;
            continue;
          case OpCode.JumpIfFalse:
            if (top > 0 && stack[top - 1].IsBool)
            {
              if (!stack[--top].AsBool)
              {
                ip = instruction.Operand;
              }

              continue;
            }

            break;
          case OpCode.Add:
            if (top >= 2 && stack[top - 2].IsInt && stack[top - 1].IsInt)
            {
              top--;
              stack[top - 1] = Value.Int(checked(stack[top - 1].UncheckedInt + stack[top].UncheckedInt));
              continue;
            }

            break;
          case OpCode.Subtract:
            if (top >= 2 && stack[top - 2].IsInt && stack[top - 1].IsInt)
            {
              top--;
              stack[top - 1] = Value.Int(checked(stack[top - 1].UncheckedInt - stack[top].UncheckedInt));
              continue;
            }

            break;
          case OpCode.Multiply:
            if (top >= 2 && stack[top - 2].IsInt && stack[top - 1].IsInt)
            {
              top--;
              stack[top - 1] = Value.Int(checked(stack[top - 1].UncheckedInt * stack[top].UncheckedInt));
              continue;
            }

            break;
          case OpCode.Remainder:
            if (top >= 2 && stack[top - 2].IsInt && stack[top - 1].IsInt)
            {
              top--;
              stack[top - 1] = Value.Int(stack[top - 1].UncheckedInt % stack[top].UncheckedInt);
              continue;
            }

            break;
          case OpCode.Less:
            if (top >= 2 && stack[top - 2].IsInt && stack[top - 1].IsInt)
            {
              top--;
              stack[top - 1] = Value.Bool(stack[top - 1].UncheckedInt < stack[top].UncheckedInt);
              continue;
            }

            break;
          case OpCode.LessEqual:
            if (top >= 2 && stack[top - 2].IsInt && stack[top - 1].IsInt)
            {
              top--;
              stack[top - 1] = Value.Bool(stack[top - 1].UncheckedInt <= stack[top].UncheckedInt);
              continue;
            }

            break;
          case OpCode.Greater:
            if (top >= 2 && stack[top - 2].IsInt && stack[top - 1].IsInt)
            {
              top--;
              stack[top - 1] = Value.Bool(stack[top - 1].UncheckedInt > stack[top].UncheckedInt);
              continue;
            }

            break;
          case OpCode.GreaterEqual:
            if (top >= 2 && stack[top - 2].IsInt && stack[top - 1].IsInt)
            {
              top--;
              stack[top - 1] = Value.Bool(stack[top - 1].UncheckedInt >= stack[top].UncheckedInt);
              continue;
            }

            break;
          case OpCode.Equal:
          case OpCode.NotEqual:
            if (top >= 2 && stack[top - 2].BothIntsOrBools(stack[top - 1]))
            {
              top--;
              stack[top - 1] = Value.Bool((stack[top - 1].UncheckedInt == stack[top].UncheckedInt) == (instruction.Op == OpCode.Equal));
              continue;
            }

            break;
          case OpCode.Not:
            if (top > 0 && stack[top - 1].IsBool)
            {
              stack[top - 1] = Value.Bool(stack[top - 1].UncheckedInt == 0);
              continue;
            }

            break;
          case OpCode.PopUnder:
            if (top - instruction.Operand >= 1)
            {
              stack[top - 1 - instruction.Operand] = stack[top - 1];
              top -= instruction.Operand;
              continue;
            }

            break;
          case OpCode.ForNext:
            // a list or a range; a set is turned into a list on the slow
            // path, once
            if (top >= 3 && top < stack.Length && stack[top - 2].IsInt)
            {
              var index = stack[top - 2].UncheckedInt;
              if (stack[top - 3].IsRange)
              {
                var range = stack[top - 3].AsRange;
                if (index >= Math.Max(0, checked(range.End - range.Start)))
                {
                  ip = instruction.Operand;
                  continue;
                }

                stack[top - 2] = Value.Int(index + 1);
                stack[top++] = Value.Int(range.Start + index);
                continue;
              }

              if (stack[top - 3].IsList)
              {
                var list = stack[top - 3].AsList;
                if (index >= list.Length)
                {
                  ip = instruction.Operand;
                  continue;
                }

                var item = list[(int)index];
                stack[top - 2] = Value.Int(index + 1);
                stack[top++] = item;
                continue;
              }
            }

            break;
          case OpCode.Append:
          {
            if (top == 0)
            {
              ThrowStackUnderflow();
            }

            var value = stack[--top];
            if (!value.IsNone)
            {
              stack[bp + instruction.Operand].AsBuffer.Add(value);
            }

            continue;
          }
          case OpCode.Call:
          {
            var calleeSlot = top - instruction.Operand - 1;
            if (calleeSlot >= 0 && stack[calleeSlot].FunctionOrNull is { } function
                && function.Arity == instruction.Operand)
            {
              ref var caller = ref _frames[_frameCount];
              caller.Ip = ip;
              caller.Base = bp;
              var callee = function.Chunk;
              _frames[++_frameCount].Chunk = callee;
              code = callee.Code;
              constants = callee.ConstantArray;
              bp = calleeSlot;
              ip = 0;
              continue;
            }

            break;
          }
          case OpCode.Return:
            if (top > 0 && _frameCount > 0)
            {
              var result = stack[top - 1];
              top = bp;
              stack[top++] = result;
              var frame = _frames[--_frameCount];
              code = frame.Chunk.Code;
              constants = frame.Chunk.ConstantArray;
              bp = frame.Base;
              ip = frame.Ip;
              continue;
            }

            break;
        }

        // Everything else, and the cases above that need more than their
        // fast path, run on the fields.
        _top = top;
        _base = bp;
        var next = ip;
        Step(instruction, ref next);
        ip = next;
        top = _top;
        bp = _base;
        var current = CurrentChunk;
        code = current.Code;
        constants = current.ConstantArray;
      }

      _top = top;
      _base = bp;
    }
  }

  // Where an error is reported: the current instruction, or, inside a
  // standard library function, whose instructions carry no place in the
  // program (Span.Hidden), the call that led into it from the program.
  private Span ErrorSpan()
  {
    var span = CurrentChunk.Spans[_ip];
    if (!span.IsHidden)
    {
      return span;
    }

    for (var i = _frameCount - 1; i >= 0; i--)
    {
      var frame = _frames[i];
      if (ReferenceEquals(frame.Chunk, StopChunk))
      {
        continue;
      }

      var call = frame.Chunk.Spans[frame.Ip - 1];
      if (!call.IsHidden)
      {
        return call;
      }
    }

    return _started ?? span;
  }

  // Running comptime expressions while compiling (see Pipeline.Comptime):
  // only computing and reading may happen then.
  internal bool CompileTime { get; init; }

  private static readonly HashSet<string> RefusedWhileCompiling =
  [
    "exit", "std.system.write_text", "std.system.create_directory", "std.system.remove_path",
    "std.system.move_path", "std.system.copy_file", "std.system.sleep_nanoseconds", "std.system.read_line",
    "std.system.read_all", "std.system.tcp_listen", "std.system.tcp_port", "std.system.tcp_peer", "std.system.tcp_accept",
    "std.system.tcp_connect", "std.system.tls_connect", "std.system.tcp_read_until", "std.system.tcp_read_exact",
    "std.system.tcp_read_all", "std.system.tcp_write", "std.system.tcp_close", "std.system.task_scope",
    "std.system.task_spawn", "std.system.task_wait", "std.system.task_wait_for", "std.system.task_cancel",
    "std.system.channel_new", "std.system.channel_send", "std.system.channel_receive", "std.system.channel_close",
    "std.system.channel_try_receive", "std.system.channel_wait_any",
  ];

  // Calls the native in calleeSlot with the values above it, puts its result
  // in the callee's place and gives the new stack top. Kept out of
  // RunInvariant, whose loop gets slower as it grows.
  [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
  private int CallNative(int calleeSlot, int argCount)
  {
    var native = _stack[calleeSlot].AsNativeFunction;
    if (CompileTime && RefusedWhileCompiling.Contains(native.FullPath))
    {
      throw new RuntimeError(native.FullPath == "exit"
        ? "exit can't run while compiling"
        : "only computing and reading can happen while compiling, not this (writing files, the network, tasks, waiting or the console)");
    }

    AssertArity(native.FullPath, native.Arity, argCount);
    _stack[calleeSlot] = native.Implementation(_nativeContext, new ReadOnlySpan<Value>(_stack, calleeSlot + 1, argCount));
    return calleeSlot + 1;
  }

  // One instruction on the fields: the slow path of RunInvariant's loop.
  // `next` is the instruction after this one, which a jump or call changes.
  private void Step(Instruction instruction, ref int next)
  {
    switch (instruction.Op)
    {
      case OpCode.Constant:
        Push(CurrentChunk.ConstantArray[instruction.Operand]);
        break;
      case OpCode.Add:
        if (BothInts())
        {
          var b = _stack[--_top].UncheckedInt;
          var a = _stack[_top - 1].UncheckedInt;
          _stack[_top - 1] = Value.Int(checked(a + b));
          break;
        }

        Arithmetic(instruction.Op);
        break;
      case OpCode.Subtract:
        if (BothInts())
        {
          var b = _stack[--_top].UncheckedInt;
          var a = _stack[_top - 1].UncheckedInt;
          _stack[_top - 1] = Value.Int(checked(a - b));
          break;
        }

        Arithmetic(instruction.Op);
        break;
      case OpCode.Multiply:
        if (BothInts())
        {
          var b = _stack[--_top].UncheckedInt;
          var a = _stack[_top - 1].UncheckedInt;
          _stack[_top - 1] = Value.Int(checked(a * b));
          break;
        }

        Arithmetic(instruction.Op);
        break;
      case OpCode.Divide:
        if (BothInts())
        {
          var b = _stack[--_top].UncheckedInt;
          var a = _stack[_top - 1].UncheckedInt;
          _stack[_top - 1] = Value.Int(a / b);
          break;
        }

        Arithmetic(instruction.Op);
        break;
      case OpCode.Remainder:
        if (BothInts())
        {
          var b = _stack[--_top].UncheckedInt;
          var a = _stack[_top - 1].UncheckedInt;
          _stack[_top - 1] = Value.Int(a % b);
          break;
        }

        Arithmetic(instruction.Op);
        break;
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
        else if (a.IsBytes)
        {
          Push(Value.Bytes([.. a.AsBytes, .. b.AsBytes]));
        }
        else
        {
          throw new RuntimeError($"expected string, list or bytes, found {a.Kind.Name()}");
        }

        break;
      }
      case OpCode.Equal:
      case OpCode.NotEqual:
      {
        if (_top < 2)
        {
          ThrowStackUnderflow();
        }

        var equal = _stack[_top - 2].Equals(_stack[_top - 1]);
        _top--;
        _stack[_top - 1] = Value.Bool(instruction.Op == OpCode.Equal ? equal : !equal);
        break;
      }
      case OpCode.Less:
        if (BothInts())
        {
          var b = _stack[--_top].UncheckedInt;
          _stack[_top - 1] = Value.Bool(_stack[_top - 1].UncheckedInt < b);
          break;
        }

        Compare(instruction.Op);
        break;
      case OpCode.LessEqual:
        if (BothInts())
        {
          var b = _stack[--_top].UncheckedInt;
          _stack[_top - 1] = Value.Bool(_stack[_top - 1].UncheckedInt <= b);
          break;
        }

        Compare(instruction.Op);
        break;
      case OpCode.Greater:
        if (BothInts())
        {
          var b = _stack[--_top].UncheckedInt;
          _stack[_top - 1] = Value.Bool(_stack[_top - 1].UncheckedInt > b);
          break;
        }

        Compare(instruction.Op);
        break;
      case OpCode.GreaterEqual:
        if (BothInts())
        {
          var b = _stack[--_top].UncheckedInt;
          _stack[_top - 1] = Value.Bool(_stack[_top - 1].UncheckedInt >= b);
          break;
        }

        Compare(instruction.Op);
        break;
      case OpCode.Not when _top > 0 && _stack[_top - 1].IsBool:
        _stack[_top - 1] = Value.Bool(!_stack[_top - 1].AsBool);
        break;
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
        if (_top - instruction.Operand < 1)
        {
          ThrowStackUnderflow();
        }

        var value = _stack[_top - 1];
        _top -= instruction.Operand;
        _stack[_top - 1] = value;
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

        var map = ValueMap.Empty;
        for (var i = instruction.Operand - 1; i >= 0; i--)
        {
          var value = Pop();
          var key = Pop();
          MapKeyComparer.EnsureKey(key);

          map = map.TryAdd(key, value)
                ?? throw new RuntimeError($"duplicate key {Value.QuotedIfString(key)} in map literal");
        }

        Push(Value.Map(map));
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
        else if (iterable.IsBytes)
        {
          var bytes = iterable.AsBytes;
          if (index >= bytes.Length)
          {
            next = instruction.Operand;
            break;
          }

          item = Value.Int(bytes[(int)index]);
        }
        else
        {
          throw new RuntimeError($"expected list, range, set or bytes, found {iterable.Kind.Name()}");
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
        if (callee.FunctionOrNull is { } function)
        {
          if (function.Arity != argCount)
          {
            AssertArity(function.Name, function.Arity, argCount);
          }

          EnterCall(function.Chunk);
          _base = calleeSlot;
          next = 0;
          break;
        }

        if (callee.IsNativeFunction)
        {
          _top = CallNative(calleeSlot, argCount);
          break;
        }

        var fn = callee.AsFunction;
        AssertArity(fn.Name, fn.Arity, argCount);

        EnterCall(fn.Chunk);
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
          CallNative(calleeSlot, argCount);
          var result = _stack[calleeSlot];
          _top = _base;
          Push(result);
          var frame = _frames[--_frameCount];
          _base = frame.Base;
          next = frame.Ip;
          break;
        }

        var fn = callee.AsFunction;
        AssertArity(fn.Name, fn.Arity, argCount);

        // The program's tail call into the standard library's code keeps
        // its frame, so an error there is reported at this call (the
        // nearest one from the program), as natively; the Return after
        // this instruction gives the value back.
        if (fn.Chunk.Spans is [{ IsHidden: true }, ..] && !_frames[_frameCount].Chunk.Spans[_ip].IsHidden)
        {
          EnterCall(fn.Chunk);
          _base = calleeSlot;
          next = 0;
          break;
        }

        // The callee and its arguments move down to the frame's start,
        // so the caller's frame, locals and all, is gone.
        Array.Copy(_stack, calleeSlot, _stack, _base, argCount + 1);
        _top = _base + argCount + 1;
        _frames[_frameCount].Chunk = fn.Chunk;
        next = 0;
        break;
      }
      case OpCode.Interpolate:
      {
        // Each part as print shows it, so strings as they are.
        var parts = new string[instruction.Operand];
        for (var i = parts.Length - 1; i >= 0; i--)
        {
          parts[i] = ValueText.Of(Pop());
        }

        Push(Value.String(string.Concat(parts)));
        break;
      }
      case OpCode.MakeStruct:
      {
        // the creation, then its values, each going straight to its field
        var count = instruction.Operand;
        if (_top < count + 1)
        {
          ThrowStackUnderflow();
        }

        var first = _top - count;
        var creation = _stack[first - 1].AsStructCreation;
        var fields = new Value[creation.Shape.FieldNames.Count];
        for (var i = 0; i < count; i++)
        {
          fields[creation.Slots[i]] = _stack[first + i];
        }

        _top = first - 1;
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
        if (_top == 0)
        {
          ThrowStackUnderflow();
        }

        var value = _stack[_top - 1];
        var shape = CurrentChunk.ConstantArray[instruction.Operand].AsEnumCase;
        _stack[_top - 1] = Value.Bool(value.IsVariant && value.AsVariant.Shape.IsSameCase(shape));
        break;
      }
      case OpCode.GetCaseValue:
      {
        if (_top == 0)
        {
          ThrowStackUnderflow();
        }

        var values = _stack[_top - 1].AsVariant.Values;
        _stack[_top - 1] = (uint)instruction.Operand < (uint)values.Count
          ? values[instruction.Operand]
          : throw new UnreachableException($"case value {instruction.Operand} is out of range");
        break;
      }
      case OpCode.MatchSwitch:
      {
        if (_top == 0)
        {
          ThrowStackUnderflow();
        }

        var table = CurrentChunk.MatchTables[_ip] ??= MatchTable.Read(CurrentChunk.Code, CurrentChunk.ConstantArray, _ip, instruction.Operand);
        var target = table.Find(_stack[_top - 1]);
        next = target >= 0 ? target : _ip + 1 + 2 * instruction.Operand;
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
      case OpCode.Statement:
        StatementHook?.AtStatement(this, instruction.Operand);
        break;
      case OpCode.Trace:
      {
        _traceLayout ??= TraceLayout.Measure(_program);
        _debug.Write(_traceLayout.Line(CurrentChunk.Spans[_ip].Start, CurrentChunk.ConstantArray[instruction.Operand].AsString,
          _stack[_top - 1]));
        break;
      }
      case OpCode.GetField:
      {
        if (_top == 0)
        {
          ThrowStackUnderflow();
        }

        var target = _stack[_top - 1].AsStruct;
        ref var cached = ref CurrentChunk.FieldCache[_ip];
        if (!ReferenceEquals(cached.Shape, target.Shape))
        {
          var name = CurrentChunk.ConstantArray[instruction.Operand].AsString;
          var index = target.Shape.IndexOf(name);
          cached = index < 0 ? throw new RuntimeError($"{target.Shape.Name} has no field '{name}'") : (target.Shape, index);
        }

        _stack[_top - 1] = target.Fields[cached.Index];
        break;
      }
      case OpCode.SetField:
      {
        var value = Pop();
        var target = Pop().AsStruct;
        var name = CurrentChunk.ConstantArray[instruction.Operand].AsString;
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
      case OpCode.SetCapture:
      {
        var value = Pop();
        Pop().AsFunction.SetCapture(instruction.Operand, value);
        break;
      }
      case OpCode.ListItem:
      {
        var items = Pop().AsList;
        var at = instruction.Operand;
        Push(items[at >= 0 ? at : items.Length + at]);
        break;
      }
      case OpCode.FailWithValue:
        throw new RuntimeError(CurrentChunk.ConstantArray[instruction.Operand].AsString + Pop());
      case OpCode.RangeToList:
      {
        var range = Pop().AsRange;
        var count = range.End > range.Start ? checked(range.End - range.Start) : 0;
        if (count > Array.MaxLength)
        {
          throw new RuntimeError($"the range {Value.Range(range.Start, range.End)} holds too many numbers for a list");
        }

        var numbers = new Value[count];
        for (var i = 0; i < numbers.Length; i++)
        {
          numbers[i] = Value.Int(range.Start + i);
        }

        Push(Value.List(numbers));
        break;
      }
      case OpCode.ListRest:
      {
        var fromEnd = (int)Pop().AsInt;
        var list = Pop();
        var end = list.AsList.Length - fromEnd;
        Push(instruction.Operand >= end ? Value.List([]) : Value.Slice(list, instruction.Operand, end));
        break;
      }
      case OpCode.RegisterOrder:
      {
        var name = Pop().AsString;
        _orders[name] = Pop();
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
        var frame = _frames[--_frameCount];
        _base = frame.Base;
        next = frame.Ip;
        break;
      }
      default:
        throw new UnreachableException($"unhandled opcode: {instruction.Op}");
    }
  }

  [System.Diagnostics.CodeAnalysis.DoesNotReturn]
  private static void ThrowStackOverflow() => throw new RuntimeError("stack overflow");

  [System.Diagnostics.CodeAnalysis.DoesNotReturn]
  private static void ThrowStackUnderflow() => throw new UnreachableException("stack underflow");

  // Enters a function from the slow path: the caller goes on after the
  // current instruction, and the function's base is set by the caller.
  private void EnterCall(Chunk chunk)
  {
    ref var caller = ref _frames[_frameCount];
    caller.Ip = _ip + 1;
    caller.Base = _base;
    _frames[++_frameCount].Chunk = chunk;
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
