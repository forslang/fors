using Fors.Syntax;

namespace Fors.Checking;

// A call to a native the type checker resolved to one shape, with what each
// type parameter turned out to be. Span is the name the native was called by.
internal sealed record CheckedNativeCall(
  Span Span,
  NativeFunctionDeclaration Declaration,
  FunctionTypeSymbol Shape,
  IReadOnlyDictionary<string, TypeSymbol> Bindings);
