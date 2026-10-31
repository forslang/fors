namespace Fors;

public sealed record BuiltinInfo(string Name, string? Module, int Arity, IReadOnlyList<BuiltinDeclaration> Declarations);
