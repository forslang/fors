using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Fors.Syntax;

namespace Fors.Checking;

// A struct creation with a spread, `ArticleView(..article, author: a)`, is
// checked as the creation it stands for, `ArticleView(id: article.id, …,
// author: a)` (inside `article >> then … { … }` when the value is more than
// a name); the compilers compile that instead. Kept by node, for as long as
// the tree it belongs to lives.
internal static class SpreadRewrites
{
  private static readonly ConditionalWeakTable<CallExpression, Expression> Table = new();

  public static void Set(CallExpression creation, Expression rewritten) => Table.AddOrUpdate(creation, rewritten);

  public static bool TryGet(CallExpression creation, [NotNullWhen(true)] out Expression? rewritten) =>
    Table.TryGetValue(creation, out rewritten);
}
