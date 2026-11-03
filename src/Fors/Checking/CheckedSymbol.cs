using Fors.Syntax;

namespace Fors.Checking;

// A name the type checker resolved, at a declaration or a use, with what it
// refers to. Pipeline.Analyze turns these into public SymbolInfos.
internal sealed record CheckedSymbol(
  Span Span,
  string Name,
  TypeSymbol Type,
  bool Mutable,
  SymbolKind Kind,
  Span Definition,
  FunctionDeclaration? Function);
