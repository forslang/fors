using Fors.Syntax;

namespace Fors.Checking;

// A call to one of the program's own functions with the right number of
// arguments, with what each type parameter turned out to be. Span is the
// name the function was called by.
internal sealed record CheckedFunctionCall(
  Span Span,
  FunctionDeclaration Function,
  FunctionTypeSymbol Signature,
  IReadOnlyDictionary<string, TypeSymbol> Bindings);
