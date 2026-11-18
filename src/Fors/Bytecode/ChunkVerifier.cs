using System.Diagnostics;
using Fors.Runtime;

namespace Fors.Bytecode;

internal static class ChunkVerifier
{
  // More globals than any program has (the VM allocates them all at once).
  private const int MaxGlobals = 1_000_000;

  public static void Verify(Chunk chunk)
  {
    ThrowIf(chunk.GlobalCount < Builtins.Functions.Count || chunk.GlobalCount > MaxGlobals);
    VerifyChunk(chunk, chunk.GlobalCount, new HashSet<Chunk>(ReferenceEqualityComparer.Instance));
  }

  // seen: a function used in several places is one chunk, checked once (a
  // file could otherwise make the checking take exponentially long).
  private static void VerifyChunk(Chunk chunk, int globalCount, HashSet<Chunk> seen)
  {
    if (!seen.Add(chunk))
    {
      return;
    }

    for (var i = 0; i < chunk.Instructions.Count; i++)
    {
      var instruction = chunk.Instructions[i];
      switch (instruction.Op)
      {
        case OpCode.Constant:
          ThrowIf(OutsideCount(instruction.Operand, chunk.Constants.Count));
          break;
        case OpCode.GetGlobal or OpCode.SetGlobal:
          ThrowIf(OutsideCount(instruction.Operand, globalCount));
          break;
        case OpCode.Jump or OpCode.JumpIfFalse or OpCode.JumpIfNotNone or OpCode.JumpIfNone or OpCode.ForNext:
          ThrowIf(OutsideJumpTarget(instruction.Operand, chunk));
          break;
        // counts of values on the stack, which never holds more than its size
        case OpCode.Call or OpCode.TailCall or OpCode.MakeList or OpCode.MakeMap or OpCode.PopUnder or OpCode.MakeClosure
          or OpCode.Interpolate or OpCode.MakeStruct or OpCode.MakeVariant or OpCode.GetCaseValue
          or OpCode.MakeTuple or OpCode.GetTupleItem:
          ThrowIf(OutsideCount(instruction.Operand, VirtualMachine.StackSize));
          break;
        case OpCode.MakeRange:
          ThrowIf(instruction.Operand is not 0 and not 1);
          break;

        // frame-relative slots: checking them needs the stack height at each instruction,
        // which the compiler tracks but the file doesn't store
        case OpCode.GetLocal or OpCode.SetLocal or OpCode.Append:
          ThrowIf(OutsideCount(instruction.Operand, VirtualMachine.StackSize));
          break;

        // the number of captures is only known when the closure is made, at runtime
        case OpCode.GetCapture or OpCode.SetCapture:
          ThrowIfNegative(instruction.Operand);
          break;

        case OpCode.RegisterOrder:
          break;

        // only in a program compiled for the debugger, never written to a file;
        // without a debugger it does nothing
        case OpCode.Statement:
          break;

        // these ignore their operand
        case OpCode.Add or OpCode.Subtract or OpCode.Multiply or OpCode.Divide or OpCode.Remainder or OpCode.Concat:
          break;
        case OpCode.Equal or OpCode.NotEqual or OpCode.Less or OpCode.LessEqual or OpCode.Greater
          or OpCode.GreaterEqual:
          break;
        case OpCode.Not or OpCode.Negate:
          break;
        case OpCode.Pop or OpCode.Return or OpCode.NewBuffer or OpCode.FinishList or OpCode.Length or OpCode.GetItem:
          break;

        case OpCode.IsCase:
          ThrowIf(OutsideCount(instruction.Operand, chunk.Constants.Count)
                  || chunk.Constants[instruction.Operand].Kind != ValueKind.EnumCase);
          break;
        case OpCode.NoMatch:
          break;
        // its pairs follow it, each a Constant and a Jump, checked as those;
        // a pair can't be another MatchSwitch, so they are read once in all
        case OpCode.MatchSwitch:
          ThrowIf(instruction.Operand < 0 || i + 2L * instruction.Operand >= chunk.Count);
          for (var pair = 0; pair < instruction.Operand; pair++)
          {
            ThrowIf(chunk.Instructions[i + 1 + 2 * pair].Op != OpCode.Constant
                    || chunk.Instructions[i + 2 + 2 * pair].Op != OpCode.Jump);
          }

          break;

        // the field's name, or the trace's label, is a string constant
        case OpCode.GetField or OpCode.SetField or OpCode.Trace:
          ThrowIf(OutsideCount(instruction.Operand, chunk.Constants.Count)
                  || !chunk.Constants[instruction.Operand].IsString);
          break;

        default:
          throw new UnreachableException($"unhandled opcode: {instruction.Op}");
      }
    }

    foreach (var constant in chunk.Constants.Where(c => c.IsFunction))
    {
      var func = constant.AsFunction;
      ThrowIfNegative(func.Arity);
      VerifyChunk(func.Chunk, globalCount, seen);
    }

    // every value a struct creation places goes to one of its fields
    foreach (var constant in chunk.Constants.Where(c => c.Kind == ValueKind.StructCreation))
    {
      var creation = constant.AsStructCreation;
      ThrowIf(creation.Slots.Any(slot => OutsideCount(slot, creation.Shape.FieldNames.Count)));
    }
  }

  // a negative target becomes a huge uint, so one comparison checks both ends
  private static bool OutsideCount(int index, int count) => (uint)index >= (uint)count;
  private static bool OutsideJumpTarget(int target, Chunk chunk) => (uint)target > (uint)chunk.Count;

  private static void ThrowIf(bool condition)
  {
    if (condition)
    {
      throw new BadFileException("the file is damaged");
    }
  }

  private static void ThrowIfNegative(int value)
  {
    ThrowIf(value < 0);
  }
}
