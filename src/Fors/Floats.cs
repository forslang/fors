using System.Globalization;

namespace Fors;

// How a float is written, the same in printed values, the syntax tree and
// the editor: the shortest text that reads back as the same number, always
// with a point or an exponent so it reads back as a float (1.0, not 1), an
// exponent written as a literal is (1e21, 1.5e-7), and inf, -inf and nan
// for the values IEEE arithmetic can give besides numbers.
internal static class Floats
{
  // The order floats compare in everywhere, operators included: by value,
  // with -0.0 equal to 0.0, and NaN equal to itself and after everything
  // else, so floats sort, and work as map keys, whatever they hold.
  public static int Compare(double a, double b)
  {
    if (double.IsNaN(a))
    {
      return double.IsNaN(b) ? 0 : 1;
    }

    return double.IsNaN(b) ? -1 : a.CompareTo(b);
  }

  // Reads a float written as Format writes one, or as a literal is: an
  // optional sign, digits with an optional fraction and exponent (1, 2.5,
  // -1e9, 2.5e-3), or inf or nan; nothing else, surrounding spaces
  // included. A number too large to be finite isn't read.
  public static bool TryParse(string text, out double value)
  {
    value = 0;
    var body = text.StartsWith('+') || text.StartsWith('-') ? text[1..] : text;
    var negative = text.StartsWith('-');
    if (body is "inf" or "nan")
    {
      value = body == "nan" ? double.NaN : negative ? double.NegativeInfinity : double.PositiveInfinity;
      return true;
    }

    var i = 0;
    var digits = Digits(body, ref i);
    if (digits == 0)
    {
      return false;
    }

    if (i < body.Length && body[i] == '.')
    {
      i++;
      if (Digits(body, ref i) == 0)
      {
        return false;
      }
    }

    if (i < body.Length && body[i] is 'e' or 'E')
    {
      i++;
      if (i < body.Length && body[i] is '+' or '-')
      {
        i++;
      }

      if (Digits(body, ref i) == 0)
      {
        return false;
      }
    }

    if (i != body.Length)
    {
      return false;
    }

    value = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
    return double.IsFinite(value);
  }

  private static int Digits(string text, ref int i)
  {
    var start = i;
    while (i < text.Length && char.IsAsciiDigit(text[i]))
    {
      i++;
    }

    return i - start;
  }

  // Alike for floats that compare equal, so -0.0 and 0.0 hash the same.
  public static int Hash(double value) =>
    value == 0 ? 0 : double.IsNaN(value) ? double.NaN.GetHashCode() : value.GetHashCode();

  public static string Format(double value)
  {
    if (double.IsNaN(value))
    {
      return "nan";
    }

    if (double.IsInfinity(value))
    {
      return value > 0 ? "inf" : "-inf";
    }

    var text = value.ToString("R", CultureInfo.InvariantCulture);
    var exponentAt = text.IndexOf('E');
    if (exponentAt >= 0)
    {
      var exponent = int.Parse(text[(exponentAt + 1)..], CultureInfo.InvariantCulture);
      return $"{text[..exponentAt]}e{exponent.ToString(CultureInfo.InvariantCulture)}";
    }

    return text.Contains('.') ? text : text + ".0";
  }
}
