using Fors.Bytecode;

namespace Fors.Runtime;

// The arms a MatchSwitch jumps to, read once from the Constant and Jump pairs
// that follow it: literals by value, cases by their shape. An equal copy of a
// case (a file read back may hold several) is found through IsSameCase and
// remembered, as is a case no arm in the table fits.
internal sealed class MatchTable
{
  private readonly Dictionary<Value, int> _literals = [];

  private readonly List<(EnumCaseShape Case, int Target)> _cases = [];

  private readonly Dictionary<EnumCaseShape, int> _found = [];

  public static MatchTable Read(Instruction[] code, Value[] constants, int at, int count)
  {
    var table = new MatchTable();
    for (var i = 0; i < count; i++)
    {
      var key = constants[code[at + 1 + 2 * i].Operand];
      var target = code[at + 2 + 2 * i].Operand;
      if (key.Kind == ValueKind.EnumCase)
      {
        table._cases.Add((key.AsEnumCase, target));
      }
      else
      {
        // the first arm with a key wins, as when the arms are tested in turn
        table._literals.TryAdd(key, target);
      }
    }

    return table;
  }

  // Where the arm for value starts, or -1 when no arm in the table fits it.
  public int Find(Value value)
  {
    if (!value.IsVariant)
    {
      return _literals.TryGetValue(value, out var literal) ? literal : -1;
    }

    var shape = value.AsVariant.Shape;
    if (_found.TryGetValue(shape, out var target))
    {
      return target;
    }

    target = -1;
    foreach (var (tested, armStart) in _cases)
    {
      if (tested.IsSameCase(shape))
      {
        target = armStart;
        break;
      }
    }

    _found[shape] = target;
    return target;
  }
}
