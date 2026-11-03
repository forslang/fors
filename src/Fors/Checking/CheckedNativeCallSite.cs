using Fors.Syntax;

namespace Fors.Checking;

// A call to a native as written, finished or not, with the types of the
// arguments it has so far, for signature help while typing. Span is the
// name the native was called by.
internal sealed record CheckedNativeCallSite(
  Span Span,
  IReadOnlyList<NativeFunctionDeclaration> Declarations,
  IReadOnlyList<FunctionTypeSymbol> Shapes,
  IReadOnlyList<TypeSymbol> ArgumentTypes);
