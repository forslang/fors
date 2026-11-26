using System.Runtime.CompilerServices;
using Fors.Syntax;

namespace Fors.Checking;

// The dictionaries a conditional impl's function copies in, beyond those of
// the impl's own functions (which the compilers read off the impl): the
// functions the type checker made for it from its trait's default bodies.
// A wrapper calling a default is compiled in the impl's file, a default
// copied for the type (one that reads Self while compiling) in the trait's;
// either way it is compiled as if inside code holding the dictionaries, and
// a use site makes it a closure of those for its types.
internal static class ImplCaptures
{
  private static readonly ConditionalWeakTable<FunctionDeclaration, IReadOnlyList<string>> Captures = new();

  public static void Set(FunctionDeclaration function, IReadOnlyList<string> names) =>
    Captures.AddOrUpdate(function, names);

  public static IReadOnlyList<string>? Of(FunctionDeclaration function) =>
    Captures.TryGetValue(function, out var names) ? names : null;
}
