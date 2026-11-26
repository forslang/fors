namespace Fors.Syntax;

// Or-patterns spread out: a pattern with `|`s, nested ones included, as the
// patterns without any it stands for, in the order they are tried.
// `Circle(1 | 2) | Dot` is `Circle(1)`, `Circle(2)` and `Dot`. The
// compilers and the coverage check work on these, each one an alternative of
// its own.
internal static class OrPatterns
{
  // More alternatives than this, once spread out, is reported by the checker.
  public const int MaxAlternatives = 256;

  // Whether the pattern holds a `|` anywhere.
  public static bool HasAlternatives(Pattern pattern) => pattern switch
  {
    OrPattern => true,
    CasePattern p => p.Arguments?.Any(HasAlternatives) ?? false,
    NamedPattern p => HasAlternatives(p.Pattern),
    TuplePattern p => p.Elements.Any(HasAlternatives),
    ListPattern p => p.Prefix.Any(HasAlternatives) || p.Suffix.Any(HasAlternatives),
    _ => false,
  };

  // How many patterns spreading it out gives, stopping just past the limit.
  public static int Count(Pattern pattern) => pattern switch
  {
    OrPattern p => Capped(p.Alternatives.Sum(a => (long)Count(a))),
    CasePattern p => Product(p.Arguments ?? []),
    NamedPattern p => Count(p.Pattern),
    TuplePattern p => Product(p.Elements),
    ListPattern p => Product([.. p.Prefix, .. p.Suffix]),
    _ => 1,
  };

  private static int Product(IEnumerable<Pattern> patterns)
  {
    long product = 1;
    foreach (var pattern in patterns)
    {
      product = Capped(product * Count(pattern));
    }

    return (int)product;
  }

  private static int Capped(long count) => (int)Math.Min(count, MaxAlternatives + 1);

  // The pattern spread out: itself when it holds no `|`.
  public static IReadOnlyList<Pattern> Expand(Pattern pattern)
  {
    if (!HasAlternatives(pattern))
    {
      return [pattern];
    }

    return pattern switch
    {
      OrPattern p => [.. p.Alternatives.SelectMany(Expand)],
      CasePattern p => [.. Combinations(p.Arguments!).Select(arguments => (Pattern)(p with { Arguments = arguments }))],
      NamedPattern p => [.. Expand(p.Pattern).Select(inner => (Pattern)(p with { Pattern = inner }))],
      TuplePattern p => [.. Combinations(p.Elements).Select(elements => (Pattern)(p with { Elements = elements }))],
      ListPattern p => [.. Combinations([.. p.Prefix, .. p.Suffix]).Select(items => (Pattern)(p with
      {
        Prefix = [.. items.Take(p.Prefix.Count)],
        Suffix = [.. items.Skip(p.Prefix.Count)],
      }))],
      _ => [pattern],
    };
  }

  // Every way to pick one spread-out pattern for each of the parts, the
  // first part's choice changing slowest, so they come in the order written.
  private static IEnumerable<IReadOnlyList<Pattern>> Combinations(IReadOnlyList<Pattern> parts)
  {
    IEnumerable<IReadOnlyList<Pattern>> result = [[]];
    foreach (var part in parts)
    {
      var choices = Expand(part);
      result = result.SelectMany(chosen => choices.Select(choice => (IReadOnlyList<Pattern>)[.. chosen, choice]));
    }

    return result;
  }
}
