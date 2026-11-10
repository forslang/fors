using Fors.Syntax;

namespace Fors.Checking;

// A call to one of the program's own functions as written, finished or not,
// with the types of the arguments it has so far, for signature help while
// typing. Span is the name the function was called by.
internal sealed record CheckedFunctionCallSite(
  Span Span,
  FunctionDeclaration Function,
  FunctionTypeSymbol Signature,
  IReadOnlyList<TypeSymbol> ArgumentTypes);
