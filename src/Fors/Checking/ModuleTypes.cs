namespace Fors.Checking;

// What a module gives the files that use it, as the checker knows it: its
// pub functions and values by name, and its pub structs.
internal sealed record ModuleTypes(
  IReadOnlyDictionary<string, TypeChecker.Variable> Members,
  IReadOnlyDictionary<string, StructDefinition> Structs);

// The structs a file can name, by the name it uses (`Point`, or
// `common.Point` through a used module). It tells the checker which names
// were looked up, so a `use` that only brings in a struct counts as used.
internal sealed class StructTable(Action<string> found)
  : Dictionary<string, StructDefinition>, IReadOnlyDictionary<string, StructDefinition>
{
  bool IReadOnlyDictionary<string, StructDefinition>.TryGetValue(string key, out StructDefinition value)
  {
    if (!TryGetValue(key, out value!))
    {
      return false;
    }

    found(key);
    return true;
  }
}
