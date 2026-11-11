namespace Fors.Checking;

// What a module gives the files that use it, as the checker knows it: its
// pub functions and values by name, and its pub structs and enums.
internal sealed record ModuleTypes(
  IReadOnlyDictionary<string, TypeChecker.Variable> Members,
  IReadOnlyDictionary<string, StructDefinition> Structs)
{
  public IReadOnlyDictionary<string, EnumDefinition> Enums { get; init; } = new Dictionary<string, EnumDefinition>();
}

// The structs or enums a file can name, by the name it uses (`Point`, or
// `common.Point` through a used module). It tells the checker which names
// were looked up, so a `use` that only brings in a type counts as used.
internal sealed class TypeTable<T>(Action<string> found) : Dictionary<string, T>, IReadOnlyDictionary<string, T>
{
  bool IReadOnlyDictionary<string, T>.TryGetValue(string key, out T value)
  {
    if (!TryGetValue(key, out value!))
    {
      return false;
    }

    found(key);
    return true;
  }
}
