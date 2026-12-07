using Fors.Syntax;

namespace Fors;

// What the type checker worked out about traits, for the compiler, which
// doesn't see types.

// Where a use of a trait's function goes.
internal abstract record TraitTarget;

// The function of the impl for the type the call was checked with.
internal sealed record ImplTarget(FunctionDeclaration Function) : TraitTarget;

// The function of a conditional impl (`impl[T: Jsonable] Jsonable for
// [T]`), with the dictionaries its type parameters' traits get for the
// type the call was checked with (Article's Jsonable, for an [Article]).
internal sealed record ConditionalImplTarget(FunctionDeclaration Function, IReadOnlyList<DictionarySource> Inner)
  : TraitTarget;

// Inside a generic function, the function at Index of the dictionary its
// hidden parameter for `TypeParameter: Trait` holds (Trait as written there).
internal sealed record DictionaryTarget(string TypeParameter, string Trait, int Index) : TraitTarget
{
  // The trait itself, for the native backend, which may compile a module's
  // generic function where its name means nothing.
  public Checking.TraitDefinition? Definition { get; init; }
}

// A dictionary a call to a generic function passes for one of its
// constraints: an impl's functions in the trait's order, or the caller's
// own dictionary for one of its type parameters.
internal abstract record DictionarySource;

internal sealed record ImplDictionary(IReadOnlyList<FunctionDeclaration> Functions) : DictionarySource;

internal sealed record ParameterDictionary(string TypeParameter, string Trait) : DictionarySource;

// A conditional impl's functions, each with the dictionaries its type
// parameters' traits get (see ConditionalImplTarget).
internal sealed record ConditionalImplDictionary(IReadOnlyList<FunctionDeclaration> Functions,
  IReadOnlyList<DictionarySource> Inner) : DictionarySource;

// The resolutions of the standard library's functions' bodies, checked once.
internal sealed record StandardResolutions(
  IReadOnlyDictionary<Expression, TraitTarget> TraitTargets,
  IReadOnlyDictionary<CallExpression, IReadOnlyList<DictionarySource>> TraitDictionaries,
  IReadOnlyDictionary<Expression, bool> ResultOperators,
  IReadOnlySet<Expression> RangeLists);

internal static class TraitNames
{
  // The hidden parameter holding the dictionary for `T: Show`: a name no
  // program can write, so it can't clash with one.
  public static string DictionaryParameter(string typeParameter, string trait) => $"{typeParameter}:{trait}";
}
