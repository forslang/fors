namespace Fors;

internal record StandardLibrary(IReadOnlyList<BuiltinInfo> Builtins, IReadOnlyList<ModuleInfo> Modules);
