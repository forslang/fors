using System.Globalization;

namespace Fors;

// A package's version: `1.2.0`, or `1.2` and `1` with the rest 0, a `v` in
// front allowed (`v1.2.0`, as Git tags are often named). Versions order by
// their numbers, so `1.10.0` comes after `1.9.0`.
public sealed record PackageVersion(int Major, int Minor, int Patch) : IComparable<PackageVersion>
{
  public static PackageVersion? Parse(string text)
  {
    var digits = text.StartsWith('v') ? text[1..] : text;
    var parts = digits.Split('.');
    if (parts.Length is < 1 or > 3)
    {
      return null;
    }

    var numbers = new int[3];
    for (var i = 0; i < parts.Length; i++)
    {
      if (parts[i].Length == 0 || !parts[i].All(char.IsAsciiDigit)
                               || !int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture,
                                 out numbers[i]))
      {
        return null;
      }
    }

    return new PackageVersion(numbers[0], numbers[1], numbers[2]);
  }

  public int CompareTo(PackageVersion? other) =>
    other is null ? 1
    : Major != other.Major ? Major.CompareTo(other.Major)
    : Minor != other.Minor ? Minor.CompareTo(other.Minor)
    : Patch.CompareTo(other.Patch);

  public override string ToString() => $"{Major}.{Minor}.{Patch}";
}
