using System.Text;

namespace Seblang.Bytecode;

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
      if (instruction.Op == OpCode.Constant)
      {
        var constant = chunk.Constants[instruction.Operand];
        var text = constant.IsString ? $"\"{constant}\"" : $"{constant}";
        builder.Append($"{instruction.Operand,-4} ({text})");
      }
      builder.Append('\n');
    }

    return builder.ToString();
  }
}
