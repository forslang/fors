using System.Text;
using System.Text.RegularExpressions;

namespace Fors.Tests;

// std.regex, written in Fors: its own tests are Fors tests next to the
// example (examples/regex/regex.tests.fors), run here through Pipeline.Test,
// and random patterns are checked against .NET's Regex, a backtracking
// engine with the same leftmost-first meaning.
public class RegexTests
{
  private static string ExampleFile(string name) =>
    Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "regex", name);

  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output);
    Assert.Empty(diagnostics);
    return output.ToString();
  }

  [Fact]
  public void TheForsTests_AllPass()
  {
    var path = ExampleFile("regex.tests.fors");
    var result = Pipeline.Test(File.ReadAllText(path), path);
    Assert.Empty(result.Diagnostics);
    Assert.Empty(result.Warnings);
    Assert.NotEmpty(result.Tests);
    Assert.All(result.Tests, test => Assert.True(test.Passed,
      $"{test.Name}: {test.Failure?.Message} expected {test.Expected} actual {test.Actual}"));
  }

  // The program printing every match of each (pattern, text), each match its
  // groups' spans ("-" for a group that took no part).
  internal static string Program(IEnumerable<(string Pattern, string Text)> cases)
  {
    var program = new StringBuilder("""
      use std.regex

      fn show(text: string, pattern: string) {
        regex.compile(pattern) >> match {
          Err(_) { "error" >> print }
          Ok(re) {
            text >> regex.find_all(re) >> std.lists.map(fn(m: regex.Match): string {
              m.groups >> std.lists.map(fn(g: regex.Group?): string {
                if g -> x { "{x.start}-{x.end}" } else { "-" }
              }) >> std.strings.join(",")
            }) >> std.strings.join(";") >> print
          }
        }
      }

      """);
    foreach (var (pattern, text) in cases)
    {
      program.Append($"show(\"{text.Replace("\n", "\\n").Replace("\t", "\\t")}\", r\"{pattern}\")\n");
    }
    return program.ToString();
  }

  internal static string Expected(IEnumerable<(string Pattern, string Text)> cases)
  {
    var expected = new StringBuilder();
    foreach (var (pattern, text) in cases)
    {
      var matches = new Regex(pattern, RegexOptions.None, TimeSpan.FromMilliseconds(100)).Matches(text);
      expected.Append(string.Join(";", matches.Select(m =>
        string.Join(",", m.Groups.Cast<Group>().Select(g => g.Success ? $"{g.Index}-{g.Index + g.Length}" : "-")))));
      expected.Append('\n');
    }
    return expected.ToString();
  }

  // Random patterns over a and b, with every construct but named groups
  // (.NET numbers those after the others), and the texts to try them on.
  internal static List<(string Pattern, string Text)> RandomCases(int seed, int count)
  {
    var random = new Random(seed);
    var cases = new List<(string, string)>();
    while (cases.Count < count)
    {
      var closed = 0;
      var pattern = Alternation(random, 3, ref closed);
      try
      {
        _ = new Regex(pattern);
      }
      catch (ArgumentException)
      {
        continue;
      }
      for (var i = 0; i < 3; i++)
      {
        var text = new string(Enumerable.Range(0, random.Next(7)).Select(_ => "abc"[random.Next(3)]).ToArray());
        try
        {
          // .NET's interpreter fails on a few nested patterns (it throws, or
          // gives a match past the text's end), and backtracks for ever on
          // others: those are left out
          var matches = new Regex(pattern, RegexOptions.None, TimeSpan.FromMilliseconds(100)).Matches(text);
          if (matches.Any(m => m.Groups.Cast<Group>().Any(g => g.Success && g.Index + g.Length > text.Length)))
          {
            continue;
          }

          // and a match can't be shorter than the pattern's least width
          // (it reports some empty matches of patterns that take a character)
          var least = LeastWidth(pattern);
          if (matches.Any(m => m.Length < least))
          {
            continue;
          }

          // and a match it reports must be the one it finds when asked to
          // match right there (it reports some with a wrong start)
          var anchored = new Regex(@"\G(?:" + pattern + ")", RegexOptions.None, TimeSpan.FromMilliseconds(100));
          if (matches.Any(m => anchored.Match(text, m.Index) is var again && (!again.Success || again.Length != m.Length)))
          {
            continue;
          }
        }
        catch (Exception)
        {
          continue;
        }
        cases.Add((pattern, text));
      }
    }
    return cases;
  }

  // The fewest characters a generated pattern can match.
  private static int LeastWidth(string pattern)
  {
    var i = 0;
    return Alternative(pattern, ref i);
  }

  private static int Alternative(string p, ref int i)
  {
    var least = Concatenation(p, ref i);
    while (i < p.Length && p[i] == '|')
    {
      i++;
      least = Math.Min(least, Concatenation(p, ref i));
    }
    return least;
  }

  private static int Concatenation(string p, ref int i)
  {
    var total = 0;
    while (i < p.Length && p[i] is not ('|' or ')'))
    {
      int width;
      if (p[i] == '(')
      {
        var around = p[i..].StartsWith("(?=") || p[i..].StartsWith("(?!") || p[i..].StartsWith("(?<=") || p[i..].StartsWith("(?<!");
        i += around ? (p[i + 2] == '<' ? 4 : 3) : p[i..].StartsWith("(?:") ? 3 : 1;
        width = Alternative(p, ref i);
        i++; // the )
        if (around)
        {
          width = 0;
        }
      }
      else if (p[i] == '[')
      {
        i = p.IndexOf(']', i) + 1;
        width = 1;
      }
      else if (p[i] == '\\')
      {
        i += 2;
        width = 0; // \b, \B, \1
      }
      else
      {
        width = p[i] is '^' or '$' ? 0 : 1;
        i++;
      }

      var times = 1;
      if (i < p.Length && p[i] is '*' or '?')
      {
        times = 0;
        i++;
      }
      else if (i < p.Length && p[i] == '+')
      {
        i++;
      }
      else if (i < p.Length && p[i] == '{')
      {
        times = p[i + 1] - '0';
        i = p.IndexOf('}', i) + 1;
      }
      if (i < p.Length && p[i] == '?')
      {
        i++;
      }
      total += width * times;
    }
    return total;
  }

  private static string Alternation(Random random, int depth, ref int closed, bool plain = false)
  {
    var first = Sequence(random, depth, ref closed, plain);
    return random.Next(4) == 0 ? first + "|" + Sequence(random, depth, ref closed, plain) : first;
  }

  private static string Sequence(Random random, int depth, ref int closed, bool plain)
  {
    var parts = new StringBuilder();
    var length = random.Next(1, 4);
    for (var i = 0; i < length; i++)
    {
      parts.Append(Piece(random, depth, ref closed, plain));
    }
    return parts.ToString();
  }

  private static readonly string[] Quantifiers = ["", "", "", "*", "+", "?", "{0,2}", "{1,2}", "{2}", "*?", "+?", "??", "{0,2}?"];

  // `plain` inside a lookbehind: .NET reads a lookbehind from right to left,
  // so what groups capture there (and backreferences to them) differ from
  // Perl's meaning, which Fors follows; only whether it matches compares.
  private static string Piece(Random random, int depth, ref int closed, bool plain)
  {
    var kind = random.Next(depth > 0 ? 15 : 7);
    if (plain && kind is 6 or 7 or 8 or 9 or >= 12)
    {
      kind = depth > 0 ? 10 : 0;
    }
    switch (kind)
    {
      case 0: return "a" + Quantifiers[random.Next(Quantifiers.Length)];
      case 1: return "b" + Quantifiers[random.Next(Quantifiers.Length)];
      case 2: return "." + Quantifiers[random.Next(Quantifiers.Length)];
      case 3: return "[ab]" + Quantifiers[random.Next(Quantifiers.Length)];
      case 4: return "[^a]" + Quantifiers[random.Next(Quantifiers.Length)];
      case 5: return new[] { "^", "$", @"\b", @"\B" }[random.Next(4)];
      case 6: return closed > 0 ? @"\1" : "a";
      case 7:
      case 8:
      case 9:
      {
        var inner = Alternation(random, depth - 1, ref closed);
        closed++;
        return "(" + inner + ")" + Quantifiers[random.Next(Quantifiers.Length)];
      }
      case 10:
      case 11:
        return "(?:" + Alternation(random, Math.Max(depth - 1, 0), ref closed, plain) + ")" + Quantifiers[random.Next(Quantifiers.Length)];
      default:
      {
        var around = new[] { "(?=", "(?!", "(?<=", "(?<!" }[random.Next(4)];
        return around + Alternation(random, depth - 1, ref closed, around.StartsWith("(?<")) + ")";
      }
    }
  }

  [Fact]
  public void RandomPatterns_MatchAsDotNetsRegexDoes()
  {
    // FORS_REGEX_FUZZ=n tries n cases, for a longer run by hand
    var count = int.TryParse(Environment.GetEnvironmentVariable("FORS_REGEX_FUZZ"), out var n) ? n : 240;
    var cases = RandomCases(seed: 2026, count);
    var actual = Run(Program(cases)).Split('\n');
    var expected = Expected(cases).Split('\n');
    var differences = cases.Select((c, i) => (c, i))
      .Where(x => actual[x.i] != expected[x.i])
      .Select(x => $"{x.c.Pattern} on \"{x.c.Text}\": fors {actual[x.i]}, .NET {expected[x.i]}")
      .Take(20)
      .ToList();
    Assert.True(differences.Count == 0, string.Join("\n", differences));
  }

  internal static readonly (string, string)[] WrittenCases =
  [
    (@"\d+", "a12b345"), (@"\w+", "hi there_x 9"), (@"\s+", "a \t b"), (@"[a-c]+", "xabcab"),
    (@"(\d{4})-(\d\d)", "2026-12-10"), (@"(?i)hello", "Hello HELLO"), (@"(?i:a)b", "Ab AB ab"),
    (@"^\w+$", "word"), (@"(?m)^\w", "ab\ncd"), (@"(?m)\w$", "ab\ncd"), (@"a.c", "abc a\nc"),
    (@"(?s)a.c", "a\nc"), (@"(a|ab)(c|bcd)(d*)", "abcd"), (@"(a+)+b", "aaab"), (@"(\w)\1", "aabbc"),
    (@"(?<=\$)\d+", "cost $30 or 40"), (@"\b\w", "one two"), (@"x*", "abxd"), (@"[^,]+", "a,b,,c"),
    (@"a{2,}", "a aa aaa"), (@"\.", "a.b"), (@"[\d\s]+", "1 2x"), (@"[a\-z]", "-"),
    (@"(?:ab)+?c", "ababc"), (@"(a)|(b)", "ab"), (@"(?!a)\w", "ab"), (@"(?<!a)b", "ab cb"),
  ];

  // For the native backend's tests: the written patterns and some random
  // ones, with replacing and splitting.
  internal static string NativeProgram() =>
    Program(WrittenCases.Concat(RandomCases(seed: 7, count: 90))) + """
      regex.compile(r"(?<k>\w+)=(?<v>\d+)") >> expect("compiles") -> pair
      "a=1, bb=22" >> regex.replace_all(pair, r"${v}:${k}") >> print
      "a=1, bb=22" >> regex.split(pair) >> print
      "a=1, bb=22" >> regex.find(pair) ?>> regex.named("k") >> print
      "one two" >> regex.replace_with(pair, fn(m: regex.Match): string { m.text }) >> print
      """;

  [Fact]
  public void WrittenPatterns_MatchAsDotNetsRegexDoes()
  {
    var cases = WrittenCases;
    Assert.Equal(Expected(cases), Run(Program(cases)));
  }

  [Fact]
  public void ItWorksByItsFullPath()
  {
    Assert.Equal("true\n", Run("""
      std.regex.compile("b+") >> expect("compiles") -> re
      "abbc" >> std.regex.is_match(re) >> print
      """));
  }
}
