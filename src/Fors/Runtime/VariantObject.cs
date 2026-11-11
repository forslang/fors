namespace Fors.Runtime;

// What a case is: its enum's name, its own name, its place among the enum's
// cases and how many values it holds. Two shapes with the same enum, place
// and name are the same case (a file read back may hold several copies).
internal sealed class EnumCaseShape(string enumName, string name, int index, int arity)
{
  public string EnumName { get; } = enumName;

  public string Name { get; } = name;

  public int Index { get; } = index;

  public int Arity { get; } = arity;

  public bool IsSameCase(EnumCaseShape other) =>
    ReferenceEquals(this, other) || (Index == other.Index && Name == other.Name && EnumName == other.EnumName);
}

// A value of an enum: its case and the case's values, never changed after
// it is made.
internal sealed class VariantObject(EnumCaseShape shape, Value[] values)
{
  public EnumCaseShape Shape { get; } = shape;

  public IReadOnlyList<Value> Values { get; } = values;
}
