namespace Fors;

// A name in a program, at its declaration or at a use: what it is, its type
// as text, where it is declared, and what an editor shows on hover (Detail as
// a line of code, Documentation from the comments above a function).
public sealed record SymbolInfo(
  Span Span,
  string Name,
  SymbolKind Kind,
  bool Mutable,
  string Type,
  Span Definition,
  string Detail,
  string Documentation);
