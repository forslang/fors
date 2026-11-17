namespace Fors;

// A name in a file and what it is, for an editor's semantic highlighting:
// a colour from what the name resolves to, which a grammar reading only
// text can't know (a parameter, a mutable variable, a function passed as a
// value, a module of one's own).
public sealed record Highlight(Span Span, HighlightKind Kind, HighlightModifiers Modifiers);

public enum HighlightKind
{
  Namespace,
  Struct,
  Enum,
  Case,
  Parameter,
  Variable,
  Field,
  Function,
  Trait,
  TypeAlias,
}

[Flags]
public enum HighlightModifiers
{
  None = 0,

  // The name is declared here.
  Declaration = 1,

  // It comes from the standard library: a native, a module of std, Ok.
  Library = 2,

  // A variable that can change (`-> mut`).
  Mutable = 4,
}
