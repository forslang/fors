namespace Fors;

// Names close to one that isn't there, for "did you mean" hints and fixes.
internal static class Spelling
{
  // The candidates a typo away from the name: at most a third of its letters
  // changed (one for a short name, none under three letters but by case), closest first, at most three, never the
  // name itself.
  internal static IReadOnlyList<string> Close(string name, IEnumerable<string> candidates)
  {
    var allowed = Math.Max(1, name.Length / 3);
    return
    [
      .. candidates
        .Where(c => c != name && c.Length > 0 && Math.Abs(c.Length - name.Length) <= allowed
                    && c.All(ch => char.IsLetterOrDigit(ch) || ch == '_'))
        .Distinct()
        .Select(c => (Name: c, Distance: Distance(c, name)))
        // a one- or two-letter name is close to too many to guess from
        .Where(c => name.Length >= 3 && c.Distance <= allowed
                    // a name differing only in case is always close
                    || string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
        .OrderBy(c => c.Distance)
        .ThenBy(c => c.Name, StringComparer.Ordinal)
        .Take(3)
        .Select(c => c.Name)
    ];
  }

  // How many letters must change, be added or be taken away to turn one
  // name into the other (Levenshtein's distance), two letters swapped
  // counting as one change (Damerau's).
  internal static int Distance(string a, string b)
  {
    var d = new int[a.Length + 1, b.Length + 1];
    for (var i = 0; i <= a.Length; i++)
    {
      d[i, 0] = i;
    }

    for (var j = 0; j <= b.Length; j++)
    {
      d[0, j] = j;
    }

    for (var i = 1; i <= a.Length; i++)
    {
      for (var j = 1; j <= b.Length; j++)
      {
        var cost = a[i - 1] == b[j - 1] ? 0 : 1;
        d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
        if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
        {
          d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
        }
      }
    }

    return d[a.Length, b.Length];
  }
}
