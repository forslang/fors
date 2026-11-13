namespace Fors.Syntax;

// A pattern of a case whose values have names (`Rect(width: w)`,
// `Rect(height)`) as a pattern for each value in the case's order, a
// wildcard for one it leaves out, so coverage and the compiler see it as
// they see one by position.
internal static class CasePatterns
{
  // Null for a case by position; mistakes (unknown names, a value matched
  // twice, a pattern without a name) are left out, the type checker reports
  // them.
  public static IReadOnlyList<Pattern>? ByPosition(CasePattern pattern, EnumCase declaration)
  {
    if (declaration.ValueNames is not { } names)
    {
      return null;
    }

    var result = new Pattern?[names.Count];
    foreach (var argument in pattern.Arguments ?? [])
    {
      var (name, inner) = argument switch
      {
        NamedPattern p => (p.Name, p.Pattern),
        BindingPattern p => (p.Name, (Pattern)p),
        _ => (null, null),
      };
      var index = names.ToList().FindIndex(n => n.Text == name);
      if (index >= 0 && result[index] is null)
      {
        result[index] = inner;
      }
    }

    return [.. result.Select(p => p ?? new WildcardPattern(Span.Empty(pattern.Span.End)))];
  }
}
