namespace Fors.Runtime;

// Text in the order of its code points, the unit `length`, `chars` and
// `slice` count in, so a back end keeping text as UTF-8 orders it the same.
// Ordinal comparison orders UTF-16 units, which puts a character past
// U+FFFF (two surrogates, D800–DFFF) before one from E000 to FFFF; moving
// the surrogates above that range at the first difference fixes it.
internal static class TextOrder
{
  public static int Compare(string a, string b)
  {
    var common = a.AsSpan().CommonPrefixLength(b);
    if (common == a.Length || common == b.Length)
    {
      return a.Length.CompareTo(b.Length);
    }

    return Fixed(a[common]).CompareTo(Fixed(b[common]));
  }

  private static int Fixed(char c) =>
    c switch
    {
      >= '\uD800' and <= '\uDFFF' => c + 0x2000,
      >= '' => c - 0x800,
      _ => c,
    };
}
