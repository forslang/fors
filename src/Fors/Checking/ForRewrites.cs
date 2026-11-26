using System.Runtime.CompilerServices;
using Fors.Syntax;

namespace Fors.Checking;

// A for the checker reads differently from how it is written: a `for` over
// a channel's receiver, `inbox >> for message { … }`, loops over
// `std.tasks.messages(inbox)`. The compilers compile the rewritten for
// instead, which shares the written one's body. Kept by node, for as long as
// the tree it belongs to lives.
internal static class ForRewrites
{
  private static readonly ConditionalWeakTable<ForExpression, ForExpression> Table = new();

  public static void Set(ForExpression written, ForExpression rewritten) => Table.AddOrUpdate(written, rewritten);

  // The for to compile in place of `loop`: its rewrite, or itself.
  public static ForExpression Of(ForExpression loop) => Table.TryGetValue(loop, out var rewritten) ? rewritten : loop;
}
