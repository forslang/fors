using System.Text;
using Fors.Runtime;

namespace Fors.Bytecode;

internal static class Disassembler
{
  public static string Disassemble(Chunk chunk)
  {
    var builder = new StringBuilder();
    for (var i = 0; i < chunk.Instructions.Count; i++)
    {
      var instruction = chunk.Instructions[i];
      var span = chunk.Spans[i];
      var linecol = $"{span.Start.Line}:{span.Start.Column}";
      builder.Append($"{i,-6:D4}{linecol,-8}{instruction.Op,-16}");
      switch (instruction.Op)
      {
        case OpCode.Constant:
        {
          var constant = chunk.Constants[instruction.Operand];
          var text = Value.QuotedIfString(constant);
          builder.Append($"{instruction.Operand,-4} ({text})");
          break;
        }
        case OpCode.SetGlobal or OpCode.GetGlobal or OpCode.SetLocal or OpCode.GetLocal or OpCode.Append:
          builder.Append($"slot {instruction.Operand}");
          break;
        case OpCode.PopUnder:
          builder.Append($"drop {instruction.Operand}");
          break;
        case OpCode.Jump or OpCode.JumpIfFalse or OpCode.JumpIfNotNone or OpCode.JumpIfNone or OpCode.ForNext:
          builder.Append($"goto {instruction.Operand:D4}");
          break;
        case OpCode.MakeList or OpCode.MakeMap or OpCode.MakeTuple:
          builder.Append($"size {instruction.Operand}");
          break;
        case OpCode.MakeRange:
          builder.Append(instruction.Operand != 0 ? "inclusive" : "exclusive");
          break;
        case OpCode.Call or OpCode.TailCall:
          builder.Append($"args {instruction.Operand}");
          break;
        case OpCode.GetCapture or OpCode.SetCapture:
          builder.Append($"capture {instruction.Operand}");
          break;
        case OpCode.MakeStruct or OpCode.MakeVariant:
          builder.Append($"size {instruction.Operand}");
          break;
        case OpCode.GetCaseValue:
          builder.Append($"value {instruction.Operand}");
          break;
        case OpCode.GetTupleItem or OpCode.ListItem or OpCode.ListRest:
          builder.Append($"item {instruction.Operand}");
          break;
        case OpCode.GetField or OpCode.SetField or OpCode.Trace or OpCode.IsCase or OpCode.FailWithValue:
          builder.Append($"{instruction.Operand,-4} ({chunk.Constants[instruction.Operand]})");
          break;
        case OpCode.MakeClosure:
          builder.Append($"captures {instruction.Operand}");
          break;
        case OpCode.Interpolate:
          builder.Append($"parts {instruction.Operand}");
          break;
        case OpCode.MatchSwitch:
          builder.Append($"arms {instruction.Operand}");
          break;
      }

      builder.Append('\n');
    }

    foreach (var constant in chunk.Constants.Where(c => c.IsFunction))
    {
      var fn = constant.AsFunction;
      builder.Append($"== {fn.Name} ==");
      builder.Append('\n');
      builder.Append(Disassemble(fn.Chunk));
    }

    return builder.ToString();
  }
}
