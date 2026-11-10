using Fors.Syntax;

namespace Fors;

internal record StandardLibrary(
  IReadOnlyList<BuiltinInfo> Builtins,
  IReadOnlyList<ModuleInfo> Modules,
  IReadOnlyDictionary<(string? Module, string Name), IReadOnlyList<NativeFunctionDeclaration>> NativeDeclarations,
  IReadOnlyDictionary<NativeFunctionDeclaration, string> NativeDocumentation,
  IReadOnlyList<StandardFunction> Functions)
{
  // The standard library's structs by name, such as Project.
  public IReadOnlyDictionary<string, StructDeclaration> Structs { get; init; } =
    new Dictionary<string, StructDeclaration>();
}
