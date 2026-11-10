namespace Fors.Runtime;

// What a struct is: its name and its fields' names in declaration order.
// Two shapes with one name are the same struct (a file read back may hold
// several copies of one).
internal sealed class StructShape(string name, IReadOnlyList<string> fieldNames)
{
  public string Name { get; } = name;

  public IReadOnlyList<string> FieldNames { get; } = fieldNames;

  public int IndexOf(string field)
  {
    for (var i = 0; i < FieldNames.Count; i++)
    {
      if (FieldNames[i] == field)
      {
        return i;
      }
    }

    return -1;
  }
}

// A struct value: its shape and its fields' values, never changed after it
// is made (a with makes a new one).
internal sealed class StructObject(StructShape shape, Value[] fields)
{
  public StructShape Shape { get; } = shape;

  public IReadOnlyList<Value> Fields { get; } = fields;

  public Value[] CopyFields() => [.. Fields];
}

// The constant a MakeStruct uses: the shape, and for each value pushed for
// it (in the order they were written, defaults last) the field it goes to.
internal sealed class StructCreation(StructShape shape, IReadOnlyList<int> slots)
{
  public StructShape Shape { get; } = shape;

  public IReadOnlyList<int> Slots { get; } = slots;
}
