namespace Fors;

// A top-level name in a file's outline: a function, a struct with its
// fields, an enum with its cases, or a variable. Span covers the whole
// declaration and NameSpan its name; Detail is a short text an editor shows
// beside the name, such as a function's parameters or a variable's type.
public sealed record OutlineItem(
  string Name,
  SymbolKind Kind,
  string Detail,
  Span Span,
  Span NameSpan,
  IReadOnlyList<OutlineItem> Children);
