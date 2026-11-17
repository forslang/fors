using System.Diagnostics;
using Fors.Runtime;

namespace Fors.Bytecode;

internal class Chunk
{
  private readonly List<Instruction> _instructions = [];

  private readonly List<Value> _constants = [];

  private readonly List<Span> _spans = [];

  public IReadOnlyList<Instruction> Instructions => _instructions;

  public IReadOnlyList<Value> Constants => _constants;

  public IReadOnlyList<Span> Spans => _spans;

  // The instructions and constants as arrays, for the VM, which reads them
  // on every instruction: indexing an array is cheaper than going through
  // IReadOnlyList. Made on first use and again after a change.
  private Instruction[]? _code;

  private Value[]? _constantArray;

  public Instruction[] Code => _code ??= [.. _instructions];

  public Value[] ConstantArray => _constantArray ??= [.. _constants];

  // For each GetField, the struct shape it last read and the field's place
  // in it, so a field is looked up by name only when the shape changes.
  private (StructShape? Shape, int Index)[]? _fieldCache;

  public (StructShape? Shape, int Index)[] FieldCache => _fieldCache ??= new (StructShape?, int)[_instructions.Count];

  // For each MatchSwitch, its table, read on first use.
  private MatchTable?[]? _matchTables;

  public MatchTable?[] MatchTables => _matchTables ??= new MatchTable?[_instructions.Count];

  public int GlobalCount { get; set; }

  // The folder std.project.path starts from, decided when compiling (the
  // project's folder, or the main file's); only the top-level chunk has one.
  public string? ProjectFolder { get; set; }

  public int Count => _instructions.Count;

  // The program's tests, compiled as functions taking nothing, and where its
  // top-level statements start: `fors test` runs the code before that (the
  // modules', and the program's functions being set up), then each test.
  // Only the top-level chunk has them; built files leave them out.
  public IReadOnlyList<CompiledTest> Tests { get; set; } = [];

  public int StatementsStart { get; set; }

  public int Add(OpCode op, Span span, int operand = 0)
  {
    var index = _instructions.Count;
    _instructions.Add(new Instruction(op, operand));
    _spans.Add(span);
    _code = null;
    _fieldCache = null;
    _matchTables = null;
    return index;
  }

  public int AddConstant(Value value)
  {
    var index = _constants.Count;
    _constants.Add(value);
    _constantArray = null;
    return index;
  }

  public void Patch(int index, int target)
  {
    if (target < 0 || target > Count)
    {
      throw new UnreachableException(
        $"target index {target} is out of bounds for instructions count {Count}");
    }

    var instruction = _instructions[index];
    if (instruction.Op is not (OpCode.Jump or OpCode.JumpIfFalse or OpCode.JumpIfNotNone or OpCode.JumpIfNone or OpCode.ForNext))
    {
      throw new UnreachableException($"instruction at index {index} is not a jump instruction, found {instruction.Op}");
    }

    _instructions[index] = instruction with { Operand = target };
    _code = null;
    _matchTables = null;
  }

  // A function's jumps that only lead to its Return return there and then,
  // which saves an instruction wherever an if or a match ends a function's
  // body. The jumps in a MatchSwitch's table are data and stay.
  public void ReturnInsteadOfJumpingToReturn()
  {
    for (var i = 0; i < _instructions.Count; i++)
    {
      var instruction = _instructions[i];
      if (instruction.Op == OpCode.MatchSwitch)
      {
        i += 2 * instruction.Operand;
        continue;
      }

      if (instruction.Op == OpCode.Jump && instruction.Operand < _instructions.Count
          && _instructions[instruction.Operand].Op == OpCode.Return)
      {
        _instructions[i] = new Instruction(OpCode.Return);
      }
    }

    _code = null;
    _matchTables = null;
  }
}

internal sealed record CompiledTest(string Name, FunctionObject Function, Span Span);
