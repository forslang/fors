using Fors.Parsing;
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

  // The prelude's enums, such as Result, visible in every program; parsed
  // with their file, so their spans point into it.
  public IReadOnlyList<EnumDeclaration> Enums { get; init; } = [];

  // The prelude's file, so the editor can describe its enums from its text.
  public Pipeline.LoadedModule? Prelude { get; init; }

  // The standard modules written as modules (with `pub`), such as std.time,
  // by path, with their files: loaded like the program's own modules.
  public IReadOnlyDictionary<string, string> ModuleFiles { get; init; } = new Dictionary<string, string>();

  // The names each module file gives (its pub functions, structs, enums,
  // cases and values), known without loading it, for hints.
  public IReadOnlyDictionary<string, IReadOnlyList<string>> ModuleNames { get; init; } =
    new Dictionary<string, IReadOnlyList<string>>();

  // The files whose functions programs get compiled in, as parsed (the same
  // nodes as the functions'), to be checked once for what their bodies'
  // trait calls and Result operators resolve to.
  public IReadOnlyList<ParseResult> FunctionFiles { get; init; } = [];
}
