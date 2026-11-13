using Fors.Syntax;

namespace Fors;

// A function of the standard library written in Fors, with a body, such as
// std.lists.map. The compiler compiles it into every program that uses it,
// so a built file runs without the Std folder; the type checker and the
// editor see it through View, the same signature as a native declaration.
// Names are the names written in its body, which may be other standard
// functions it needs compiled in along with it.
internal sealed record StandardFunction(
  string? Module,
  FunctionDeclaration Declaration,
  NativeFunctionDeclaration View,
  IReadOnlySet<string> Names);
