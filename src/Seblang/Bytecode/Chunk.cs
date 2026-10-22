using Seblang.Runtime;

namespace Seblang.Bytecode;

internal class Chunk
{
  private readonly List<Instruction> _instructions = [];

  private readonly List<Value> _constants = [];

  private readonly List<Span> _spans = [];

  public IReadOnlyList<Instruction> Instructions => _instructions;

  public IReadOnlyList<Value> Constants => _constants;

  public IReadOnlyList<Span> Spans => _spans;

  public int GlobalCount { get; set; }

  public int Add(OpCode op, Span span, int operand = 0)
  {
    var index = _instructions.Count;
    _instructions.Add(new Instruction(op, operand));
    _spans.Add(span);
    return index;
  }

  public int AddConstant(Value value)
  {
    var index = _constants.Count;
    _constants.Add(value);
    return index;
  }
}
