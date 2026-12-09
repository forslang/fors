using System.Text;

namespace Fors;

// A .env file's variables, in the order first written (a later line for
// the same name changes its value), or what is wrong with its lines.
public sealed record DotEnvFile(IReadOnlyDictionary<string, string> Values, IReadOnlyList<Diagnostic> Diagnostics);

// Reading .env files: `NAME=value` lines, `#` comments and blank lines. A
// value may be in double quotes, where `\"`, `\\`, `\n`, `\r` and `\t` are
// escapes, or in single quotes, taken as written; an unquoted value runs to
// the end of the line or to a `#` with a space before it, its spaces around
// trimmed. A line may start with `export `, as shells write it. Nothing is
// interpolated (`${HOME}` stays as written). Each line that isn't one of
// these is a diagnostic at its line and column; the file's good lines are
// still read. Pure: it reads text and touches no environment, so `fors run`
// and, later, a std.env function can share it.
public static class DotEnv
{
  public static DotEnvFile Parse(string text)
  {
    var values = new Dictionary<string, string>(StringComparer.Ordinal);
    var diagnostics = new List<Diagnostic>();
    var start = 0;
    var number = 0;
    while (start <= text.Length)
    {
      var end = text.IndexOf('\n', start);
      var lineEnd = end < 0 ? text.Length : end;
      var line = text[start..lineEnd].TrimEnd('\r');
      number++;
      if (ReadLine(line, out var name, out var value, out var problem, out var column))
      {
        if (name is not null)
        {
          values[name] = value!;
        }
      }
      else
      {
        var at = new Position(start + column - 1, number, column);
        diagnostics.Add(new Diagnostic(problem!, new Span(at, at with { Index = at.Index + 1, Column = column + 1 })));
      }

      if (end < 0)
      {
        break;
      }

      start = end + 1;
    }

    return new DotEnvFile(values, diagnostics);
  }

  // Whether a name can be a variable's: letters, digits and '_', not
  // starting with a digit.
  public static bool IsName(string name) =>
    name.Length > 0 && !char.IsAsciiDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

  // A line: true with no name for a blank or comment line; false with the
  // problem and its column (from 1) for a malformed one.
  private static bool ReadLine(string line, out string? name, out string? value, out string? problem,
    out int column)
  {
    name = null;
    value = null;
    problem = null;
    column = 1;
    var i = Skip(line, 0);
    if (i == line.Length || line[i] == '#')
    {
      return true;
    }

    if (line.AsSpan(i).StartsWith("export") && i + 6 < line.Length && line[i + 6] is ' ' or '\t')
    {
      i = Skip(line, i + 6);
    }

    var nameStart = i;
    while (i < line.Length && line[i] != '=' && line[i] is not (' ' or '\t'))
    {
      i++;
    }

    var written = line[nameStart..i];
    var afterName = Skip(line, i);
    if (afterName == line.Length || line[afterName] != '=')
    {
      column = (written.Length == 0 ? afterName : nameStart) + 1;
      problem = written.Length == 0
        ? "expected a variable's name before '='"
        : $"expected '=' after '{written}': each line is NAME=value";
      return false;
    }

    if (!IsName(written))
    {
      column = nameStart + 1;
      problem = written.Length == 0
        ? "expected a variable's name before '='"
        : $"'{written}' isn't a variable's name: letters, digits and '_', not starting with a digit";
      return false;
    }

    i = Skip(line, afterName + 1);
    if (i < line.Length && line[i] is '"' or '\'')
    {
      var quote = line[i];
      var text = new StringBuilder();
      var j = i + 1;
      var closed = false;
      while (j < line.Length)
      {
        var c = line[j];
        if (c == quote)
        {
          closed = true;
          j++;
          break;
        }

        if (c == '\\' && quote == '"' && j + 1 < line.Length)
        {
          var escaped = line[j + 1] switch
          {
            '"' => '"',
            '\\' => '\\',
            'n' => '\n',
            'r' => '\r',
            't' => '\t',
            _ => (char?)null,
          };
          if (escaped is { } character)
          {
            text.Append(character);
            j += 2;
            continue;
          }
        }

        text.Append(c);
        j++;
      }

      if (!closed)
      {
        column = i + 1;
        problem = $"this {(quote == '"' ? "double" : "single")}-quoted value isn't closed on its line";
        return false;
      }

      var rest = Skip(line, j);
      if (rest < line.Length && line[rest] != '#')
      {
        column = rest + 1;
        problem = "unexpected text after the closing quote (a comment starts with '#')";
        return false;
      }

      name = written;
      value = text.ToString();
      return true;
    }

    // unquoted: to the end of the line, or a comment after a space
    var valueEnd = line.Length;
    for (var j = i; j < line.Length; j++)
    {
      if (line[j] == '#' && line[j - 1] is ' ' or '\t')
      {
        valueEnd = j;
        break;
      }
    }

    name = written;
    value = line[i..valueEnd].Trim(' ', '\t');
    return true;
  }

  private static int Skip(string line, int i)
  {
    while (i < line.Length && line[i] is ' ' or '\t')
    {
      i++;
    }

    return i;
  }
}
