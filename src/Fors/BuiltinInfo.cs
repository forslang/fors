namespace Fors;

public sealed record BuiltinDeclaration(string Signature, string Documentation, string File, Span Span);

public sealed record BuiltinInfo(string Name, string? Module, int Arity, IReadOnlyList<BuiltinDeclaration> Declarations);
