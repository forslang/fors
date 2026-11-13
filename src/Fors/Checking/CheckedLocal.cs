using Fors.Syntax;

namespace Fors.Checking;

// A local name (a parameter, a bind inside a block, a for or then variable)
// and the span in which it is visible, from its declaration to the end of
// its block, body or loop, for completion.
internal sealed record CheckedLocal(
  string Name,
  SymbolKind Kind,
  bool Mutable,
  TypeSymbol Type,
  Span Definition,
  Span Visible)
{
  // A function declared in a block.
  public FunctionDeclaration? Function { get; init; }
}
