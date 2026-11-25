namespace Fors.Checking;

// What a module gives the files that use it, as the checker knows it: its
// pub functions and values by name, and its pub structs and enums.
internal sealed record ModuleTypes(
  IReadOnlyDictionary<string, TypeChecker.Variable> Members,
  IReadOnlyDictionary<string, StructDefinition> Structs)
{
  public IReadOnlyDictionary<string, EnumDefinition> Enums { get; init; } = new Dictionary<string, EnumDefinition>();

  public IReadOnlyDictionary<string, TraitDefinition> Traits { get; init; } =
    new Dictionary<string, TraitDefinition>();

  public IReadOnlyDictionary<string, TypeAliasDefinition> TypeAliases { get; init; } =
    new Dictionary<string, TypeAliasDefinition>();

  // The module's checker, which makes and checks the copies of its
  // functions that read their type while compiling (see
  // TypeChecker.Comptime) for the files that call them.
  public TypeChecker? Owner { get; init; }

  // The traits its generic functions take, so a call from another file
  // passes their dictionaries.
  public IReadOnlyDictionary<Syntax.FunctionDeclaration,
    List<(string TypeParameter, TraitDefinition Trait, string Written)>> Constraints { get; init; } =
    new Dictionary<Syntax.FunctionDeclaration, List<(string, TraitDefinition, string)>>();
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
