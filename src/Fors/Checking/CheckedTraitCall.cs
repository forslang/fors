using Fors.Syntax;

namespace Fors.Checking;

// A call to a trait's function, for the editor: the function as the trait
// declares it, what the arguments gave its Self, and the impl the call goes
// to when its type is known. Span is the name it was called by.
internal sealed record CheckedTraitCall(
  Span Span,
  string Trait,
  TraitFunction Function,
  FunctionTypeSymbol Signature,
  IReadOnlyDictionary<string, TypeSymbol> Bindings,
  ImplDeclaration? Impl);
