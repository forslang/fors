using System.Text;

namespace Fors;

// std.json's styles for names (json.Styled), as the derive's check of
// clashing keys needs them; kept in step with `styled` in Std/json.fors.
internal static class JsonStyles
{
  public static string Styled(string name, string? style)
  {
    if (style is null)
    {
      return name;
    }

    var words = Words(name);
    return style switch
    {
      "Camel" => string.Concat(words.Select((w, i) => i == 0 ? w.ToLowerInvariant() : Capitalized(w))),
      "Pascal" => string.Concat(words.Select(Capitalized)),
      "Snake" => string.Join('_', words.Select(w => w.ToLowerInvariant())),
      "Kebab" => string.Join('-', words.Select(w => w.ToLowerInvariant())),
      "Upper" => string.Join('_', words.Select(w => w.ToUpperInvariant())),
      _ => name,
    };
  }

  private static string Capitalized(string word) =>
    word.Length == 0 ? word : char.ToUpperInvariant(word[0]) + word[1..].ToLowerInvariant();

  // At `_` and `-`, and where a capital letter starts a word: after a
  // small letter or a digit, or before a small letter after a capital.
  private static List<string> Words(string name)
  {
    var words = new List<string>();
    var word = new StringBuilder();
    for (var i = 0; i < name.Length; i++)
    {
      var c = name[i];
      if (c is '_' or '-')
      {
        if (word.Length > 0)
        {
          words.Add(word.ToString());
        }

        word.Clear();
        continue;
      }

      if (char.IsUpper(c) && word.Length > 0)
      {
        var before = name[i - 1];
        var after = i + 1 < name.Length ? name[i + 1] : ' ';
        if (char.IsLower(before) || char.IsAsciiDigit(before) || (char.IsUpper(before) && char.IsLower(after)))
        {
          words.Add(word.ToString());
          word.Clear();
        }
      }

      word.Append(c);
    }

    if (word.Length > 0)
    {
      words.Add(word.ToString());
    }

    return words;
  }
}
