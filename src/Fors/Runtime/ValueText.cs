using System.Globalization;

namespace Fors.Runtime;

// A value as print shows it, without a StringBuilder for the common kinds,
// which interpolation, string, print and write would otherwise make for
// every number.
internal static class ValueText
{
  public static string Of(Value value)
  {
    if (value.IsString)
    {
      return value.AsString;
    }

    if (value.IsInt)
    {
      return value.UncheckedInt.ToString(CultureInfo.InvariantCulture);
    }

    if (value.IsBool)
    {
      return value.AsBool ? "true" : "false";
    }

    return value.ToString();
  }
}
