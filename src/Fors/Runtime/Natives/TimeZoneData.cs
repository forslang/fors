using System.Text;

namespace Fors.Runtime.Natives;

// The time zone database Fors carries (runtime/tzdata.bin, made by
// tools/tzdata/build.py, embedded in Fors.dll), for std.system's tz_
// primitives: a zone's TZif bytes by IANA name, the names, the release, and
// the Windows zone ids' IANA names. Native programs read the same file
// (runtime/src/tz.rs).
internal static class TimeZoneData
{
  private static readonly Lazy<Database> Data = new(Read);

  public static byte[]? Zone(string name) => Data.Value.ByName.GetValueOrDefault(name);

  public static IReadOnlyList<string> Names => Data.Value.Names;

  public static string Version => Data.Value.Version;

  // The IANA name of the machine's zone where Windows names it its own way;
  // none elsewhere, where std.time.zones reads /etc/localtime itself.
  public static string? HostZone()
  {
    if (!OperatingSystem.IsWindows())
    {
      return null;
    }

    var id = TimeZoneInfo.Local.Id;
    return id.Contains('/') ? id : Data.Value.Windows.GetValueOrDefault(id);
  }

  private sealed record Database(
    string Version, List<string> Names, Dictionary<string, byte[]> ByName, Dictionary<string, string> Windows);

  // The layout build.py writes; a mistake in it is a bug, not an input.
  private static Database Read()
  {
    using var stream = typeof(TimeZoneData).Assembly.GetManifestResourceStream("tzdata.bin")
                       ?? throw new InvalidOperationException("Fors.dll has no tzdata.bin");
    using var reader = new BinaryReader(stream);
    if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "FTZ1")
    {
      throw new InvalidOperationException("tzdata.bin isn't a Fors time zone database");
    }

    string Text() => Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadUInt16()));

    var version = Text();
    var places = new List<(string Name, int Offset, int Length)>();
    for (var count = reader.ReadUInt32(); count > 0; count--)
    {
      var name = Text();
      places.Add((name, (int)reader.ReadUInt32(), (int)reader.ReadUInt32()));
    }

    var windows = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var count = reader.ReadUInt32(); count > 0; count--)
    {
      var id = Text();
      windows[id] = Text();
    }

    var data = reader.ReadBytes((int)reader.ReadUInt32());
    var byName = places.ToDictionary(
      place => place.Name, place => data[place.Offset..(place.Offset + place.Length)], StringComparer.Ordinal);
    return new Database(version, [.. places.Select(place => place.Name)], byName, windows);
  }
}
