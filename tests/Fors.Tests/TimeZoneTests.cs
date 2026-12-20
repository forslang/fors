using System.Globalization;

namespace Fors.Tests;

// std.time.zones and the functions in std.time.timestamps that take a zone:
// zones read from the system's tz database or the copy Fors carries
// (FORS_TZDATA=embedded), parsed from TZif in Fors, with the POSIX rule
// after the last change; checked by hand around Stockholm's 2026 changes
// and against .NET's TimeZoneInfo (which reads the system's files, or the
// registry on Windows) over thousands of moments and every local time
// around a change.
public class TimeZoneTests
{
  private const string Uses =
    "use std.time.zones\nuse std.time.timestamps\nuse std.time.timestamps.Resolved\nuse std.time.dates\nuse std.time.date_times\nuse std.time.durations\n";

  private static readonly Dictionary<string, string> Embedded = new() { ["FORS_TZDATA"] = "embedded" };

  private static string Run(string source, IReadOnlyDictionary<string, string>? environment = null)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(Uses + source, output, environment: environment);
    Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.Span.Start.Line}: {e.MessageWithHint}")));
    return output.ToString();
  }

  private static string[] Lines(string source, IReadOnlyDictionary<string, string>? environment = null) =>
    Run(source, environment).TrimEnd('\n').Split('\n');

  public static TheoryData<bool> Sources => new() { false, true };

  [Theory]
  [MemberData(nameof(Sources))]
  public void Stockholm_ChangesItsClocksIn2026(bool embedded)
  {
    const string source = """
      zones.named("Europe/Stockholm") >> expect("there") -> sweden
      ["2026-03-29T00:59:59Z", "2026-03-29T01:00:00Z", "2026-10-25T00:59:59Z", "2026-10-25T01:00:00Z"] >> for text {
        text >> timestamps.parse >> expect("a moment") -> t
        "{t >> timestamps.format_in(sweden)} {t >> timestamps.abbreviation_in(sweden)} {(t >> timestamps.offset_in(sweden)) >> durations.to_seconds}" >> print
      }
      """;
    Assert.Equal(
    [
      "2026-03-29T01:59:59+01:00 CET 3600",
      "2026-03-29T03:00:00+02:00 CEST 7200",
      "2026-10-25T02:59:59+02:00 CEST 7200",
      "2026-10-25T02:00:00+01:00 CET 3600",
    ], Lines(source, embedded ? Embedded : null));
  }

  [Theory]
  [MemberData(nameof(Sources))]
  public void ADayWhenTheClocksChange_Is23Or25HoursLong(bool embedded)
  {
    const string source = """
      zones.named("Europe/Stockholm") >> expect("there") -> sweden
      [dates.new(2026, 3, 29), dates.new(2026, 10, 25), dates.new(2026, 6, 1)] >> for made {
        made >> expect("a date") -> day
        day >> timestamps.start_of_day(sweden) -> start
        day >> dates.add_days(1) >> timestamps.start_of_day(sweden) -> next
        "{start >> timestamps.format} {start >> timestamps.format_in(sweden)} {(timestamps.between(start, next) >> durations.to_seconds) / 3600}" >> print
      }
      """;
    Assert.Equal(
    [
      "2026-03-28T23:00:00Z 2026-03-29T00:00:00+01:00 23",
      "2026-10-24T22:00:00Z 2026-10-25T00:00:00+02:00 25",
      "2026-05-31T22:00:00Z 2026-06-01T00:00:00+02:00 24",
    ], Lines(source, embedded ? Embedded : null));
  }

  [Fact]
  public void ATimeTheClocksSkipOrShowTwice_ResolvesBothWays()
  {
    const string source = """
      zones.named("Europe/Stockholm") >> expect("there") -> sweden
      fn show(t: timestamps.Timestamp, zone: zones.Zone): string { t >> timestamps.format_in(zone) }
      ["2026-03-29T02:30:00", "2026-10-25T02:30:00", "2026-07-01T12:00:00", "2026-03-29T03:00:00", "2026-10-25T03:00:00"] >> for text {
        text >> date_times.parse >> expect("a date and time") -> local
        local >> timestamps.resolve_in(sweden) >> match {
          Exactly(moment) { "exactly {moment >> show(sweden)}" }
          Gap(earlier, later) { "gap {earlier >> show(sweden)} {later >> show(sweden)}" }
          Twice(earlier, later) { "twice {earlier >> show(sweden)} {later >> show(sweden)}" }
        } -> resolved
        "{resolved}; {local >> timestamps.from_zone(sweden) >> show(sweden)}" >> print
      }
      """;
    Assert.Equal(
    [
      "gap 2026-03-29T01:30:00+01:00 2026-03-29T03:30:00+02:00; 2026-03-29T03:30:00+02:00",
      "twice 2026-10-25T02:30:00+02:00 2026-10-25T02:30:00+01:00; 2026-10-25T02:30:00+02:00",
      "exactly 2026-07-01T12:00:00+02:00; 2026-07-01T12:00:00+02:00",
      "exactly 2026-03-29T03:00:00+02:00; 2026-03-29T03:00:00+02:00",
      "exactly 2026-10-25T03:00:00+01:00; 2026-10-25T03:00:00+01:00",
    ], Lines(source));
  }

  [Fact]
  public void MidnightTheClocksSkip_StartsTheDayWhenTheyJump()
  {
    // Santiago's clocks go from Saturday 24:00 to Sunday 01:00
    const string source = """
      zones.named("America/Santiago") >> expect("there") -> santiago
      dates.new(2026, 9, 6) >> expect("a date") -> day
      day >> timestamps.start_of_day(santiago) -> start
      day >> dates.add_days(1) >> timestamps.start_of_day(santiago) -> next
      start >> timestamps.format_in(santiago) >> print
      timestamps.between(start, next) >> durations.to_seconds >> print
      """;
    Assert.Equal(["2026-09-06T01:00:00-03:00", "82800"], Lines(source));
  }

  [Theory]
  [MemberData(nameof(Sources))]
  public void OtherZones_AreRead(bool embedded)
  {
    const string source = """
      "2026-01-15T12:00:00Z" >> timestamps.parse >> expect("") -> winter
      "2026-07-15T12:00:00Z" >> timestamps.parse >> expect("") -> summer
      ["UTC", "Asia/Tokyo", "Australia/Sydney", "America/New_York", "Asia/Kolkata", "Etc/GMT+5"] >> for name {
        zones.named(name) >> expect("there") -> zone
        "{zone.name}: {winter >> timestamps.format_in(zone)} {winter >> timestamps.abbreviation_in(zone)} {summer >> timestamps.format_in(zone)} {summer >> timestamps.abbreviation_in(zone)}" >> print
      }
      zones.named("Australia/Sydney") >> expect("there") -> sydney
      ["2026-04-04T15:59:59Z", "2026-04-04T16:00:00Z", "2026-10-03T15:59:59Z", "2026-10-03T16:00:00Z"] >> for text {
        text >> timestamps.parse >> expect("") >> timestamps.format_in(sydney) >> print
      }
      """;
    Assert.Equal(
    [
      "UTC: 2026-01-15T12:00:00+00:00 UTC 2026-07-15T12:00:00+00:00 UTC",
      "Asia/Tokyo: 2026-01-15T21:00:00+09:00 JST 2026-07-15T21:00:00+09:00 JST",
      "Australia/Sydney: 2026-01-15T23:00:00+11:00 AEDT 2026-07-15T22:00:00+10:00 AEST",
      "America/New_York: 2026-01-15T07:00:00-05:00 EST 2026-07-15T08:00:00-04:00 EDT",
      "Asia/Kolkata: 2026-01-15T17:30:00+05:30 IST 2026-07-15T17:30:00+05:30 IST",
      "Etc/GMT+5: 2026-01-15T07:00:00-05:00 -05 2026-07-15T07:00:00-05:00 -05",
      "2026-04-05T02:59:59+11:00",
      "2026-04-05T02:00:00+10:00",
      "2026-10-04T01:59:59+10:00",
      "2026-10-04T03:00:00+11:00",
    ], Lines(source, embedded ? Embedded : null));
  }

  [Fact]
  public void AZoneThatIsntThere_IsAnError()
  {
    const string source = """
      ["Europe/Stockolm", "stockholm", "europe/stockholm", "Mars/Olympus", "", "../etc/passwd", "/etc/passwd", "Europe/../UTC", "a//b"] >> for name {
        zones.named(name) >> match {
          Ok(zone) { "found {zone.name}" }
          Err(why) { why }
        } >> print
      }
      """;
    Assert.Equal(
    [
      "there is no time zone named 'Europe/Stockolm' (did you mean 'Europe/Stockholm'?)",
      "there is no time zone named 'stockholm' (did you mean 'Europe/Stockholm'?)",
      "there is no time zone named 'europe/stockholm' (did you mean 'Europe/Stockholm'?)",
      "there is no time zone named 'Mars/Olympus'",
      "'' isn't a time zone's name (such as Europe/Stockholm)",
      "'../etc/passwd' isn't a time zone's name (such as Europe/Stockholm)",
      "'/etc/passwd' isn't a time zone's name (such as Europe/Stockholm)",
      "'Europe/../UTC' isn't a time zone's name (such as Europe/Stockholm)",
      "'a//b' isn't a time zone's name (such as Europe/Stockholm)",
    ], Lines(source));
  }

  // Decades past the last change the files list, where the POSIX rule
  // gives the changes.
  [Theory]
  [MemberData(nameof(Sources))]
  public void TheRule_GivesTheChangesFarAhead(bool embedded)
  {
    const string source = """
      zones.named("Europe/Stockholm") >> expect("there") -> sweden
      ["2087-03-30T00:59:59Z", "2087-03-30T01:00:00Z", "2087-10-26T00:59:59Z", "2087-10-26T01:00:00Z"] >> for text {
        text >> timestamps.parse >> expect("") >> timestamps.format_in(sweden) >> print
      }
      """;
    Assert.Equal(
    [
      "2087-03-30T01:59:59+01:00",
      "2087-03-30T03:00:00+02:00",
      "2087-10-26T02:59:59+02:00",
      "2087-10-26T02:00:00+01:00",
    ], Lines(source, embedded ? Embedded : null));
  }

  // Not America/Santiago, whose rule changes the clocks at 24:00, which .NET
  // misreads past the files' last change (zdump agrees with Fors; see
  // SantiagosRule_ChangesAtMidnight).
  // As zdump shows it: the rule <-04>4<-03>,M9.1.6/24,M4.1.6/24, whose
  // changes are at 24:00 on a Saturday.
  [Theory]
  [MemberData(nameof(Sources))]
  public void SantiagosRule_ChangesAtMidnight(bool embedded)
  {
    const string source = """
      zones.named("America/Santiago") >> expect("there") -> santiago
      ["2045-04-01T08:41:06Z", "2045-04-02T02:59:59Z", "2045-04-02T03:00:00Z", "2045-09-03T03:59:59Z", "2045-09-03T04:00:00Z"] >> for text {
        text >> timestamps.parse >> expect("") >> timestamps.format_in(santiago) >> print
      }
      """;
    Assert.Equal(
    [
      "2045-04-01T05:41:06-03:00",
      "2045-04-01T23:59:59-03:00",
      "2045-04-01T23:00:00-04:00",
      "2045-09-02T23:59:59-04:00",
      "2045-09-03T01:00:00-03:00",
    ], Lines(source, embedded ? Embedded : null));
  }

  private static readonly string[] Compared =
  [
    "Europe/Stockholm", "America/New_York", "Australia/Sydney", "Australia/Lord_Howe",
    "Asia/Tokyo", "Asia/Kolkata", "Pacific/Chatham", "America/St_Johns", "Pacific/Apia",
    "Europe/Dublin", "Asia/Tehran", "America/Sao_Paulo",
    // Windows misses Ramadans when Morocco's clocks went back, and its
    // staying at +01:00 from October 2018
    .. OperatingSystem.IsWindows() ? Array.Empty<string>() : ["Africa/Casablanca"],
  ];

  // Moments from 1950 to 2150, about a month apart, with seconds that
  // aren't round. From 2007 on Windows, whose registry has the rules of
  // later years only and gives the years before them the oldest one
  // (summer time in Stockholm in 1950).
  private static readonly long[] Moments =
  [
    .. Enumerable.Range(0, 2400).Select(i => -631152000L + i * 2629747L + i % 61)
      .Where(s => !OperatingSystem.IsWindows() || s >= new DateTimeOffset(2007, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds()),
  ];

  [Theory]
  [MemberData(nameof(Sources))]
  public void Offsets_MatchDotNet(bool embedded)
  {
    if (!Compared.All(HasDotNetZone))
    {
      return;
    }

    var source = $$"""
      [{{string.Join(", ", Compared.Select(name => $"\"{name}\""))}}] >> for name {
        zones.named(name) >> expect("there") -> zone
        [{{string.Join(", ", Moments)}}] >> for s { (zone >> zones.period_at(s)).offset_seconds >> print }
      }
      """;
    var expected = Compared.SelectMany(name =>
    {
      var zone = TimeZoneInfo.FindSystemTimeZoneById(name);
      return Moments.Select(s =>
        ((long)zone.GetUtcOffset(DateTimeOffset.FromUnixTimeSeconds(s)).TotalSeconds).ToString(CultureInfo.InvariantCulture));
    });
    Assert.Equal(expected, Lines(source, embedded ? Embedded : null));
  }

  // Every local time from two hours before each change to two after, in
  // quarter hours, as .NET sees it: skipped (a gap), shown twice, or once.
  // Not Europe/Dublin, whose winter time is its "daylight saving" (an
  // hour less), and not Africa/Casablanca, whose Ramadan time is too: .NET
  // takes the hours their clocks skip or show twice as ordinary ones.
  [Fact]
  public void LocalTimesAroundEveryChange_ResolveAsDotNetSays()
  {
    string[] names = ["Europe/Stockholm", "America/New_York", "Australia/Sydney", "Australia/Lord_Howe",
      "America/Santiago", "Pacific/Chatham", "America/St_Johns"];
    if (!names.All(HasDotNetZone))
    {
      return;
    }

    var cases = new List<(string Zone, DateTime Local)>();
    foreach (var name in names)
    {
      var zone = TimeZoneInfo.FindSystemTimeZoneById(name);
      var at = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
      var offset = zone.GetUtcOffset(at);
      for (; at.Year < 2032; at = at.AddHours(1))
      {
        var now = zone.GetUtcOffset(at);
        if (now == offset)
        {
          continue;
        }

        var local = DateTime.SpecifyKind(at.UtcDateTime + offset, DateTimeKind.Unspecified);
        for (var minutes = -120; minutes <= 120; minutes += 15)
        {
          cases.Add((name, local.AddMinutes(minutes)));
        }

        offset = now;
      }
    }

    var source = $$"""
      [{{string.Join(", ", cases.Select(c => $"(\"{c.Zone}\", \"{c.Local:yyyy-MM-ddTHH:mm:ss}\")"))}}] >> for (name, text) {
        zones.named(name) >> expect("there") -> zone
        text >> date_times.parse >> expect("a date and time") >> timestamps.resolve_in(zone) >> match {
          Exactly(moment) { "exactly {moment.nanoseconds / 1000000000}" }
          Gap(earlier, later) { "gap {earlier.nanoseconds / 1000000000} {later.nanoseconds / 1000000000}" }
          Twice(earlier, later) { "twice {earlier.nanoseconds / 1000000000} {later.nanoseconds / 1000000000}" }
        } >> print
      }
      """;
    var expected = cases.Select(c =>
    {
      var zone = TimeZoneInfo.FindSystemTimeZoneById(c.Zone);
      var local = new DateTimeOffset(c.Local, TimeSpan.Zero).ToUnixTimeSeconds();
      if (zone.IsInvalidTime(c.Local))
      {
        var before = (long)zone.GetUtcOffset(c.Local.AddHours(-26)).TotalSeconds;
        var after = (long)zone.GetUtcOffset(c.Local.AddHours(26)).TotalSeconds;
        return $"gap {local - Math.Max(before, after)} {local - Math.Min(before, after)}";
      }

      if (zone.IsAmbiguousTime(c.Local))
      {
        var offsets = zone.GetAmbiguousTimeOffsets(c.Local).Select(o => (long)o.TotalSeconds).ToList();
        return $"twice {local - offsets.Max()} {local - offsets.Min()}";
      }

      return $"exactly {local - (long)zone.GetUtcOffset(c.Local).TotalSeconds}";
    });
    Assert.Equal(expected, Lines(source));
  }

  [Theory]
  [InlineData("Asia/Tokyo", "Asia/Tokyo 2026-07-15T21:00:00+09:00")]
  [InlineData(":Asia/Tokyo", "Asia/Tokyo 2026-07-15T21:00:00+09:00")]
  [InlineData("CET-1CEST,M3.5.0,M10.5.0/3", "CET-1CEST,M3.5.0,M10.5.0/3 2026-07-15T14:00:00+02:00")]
  [InlineData("<+0530>-5:30", "<+0530>-5:30 2026-07-15T17:30:00+05:30")]
  [InlineData("EST5EDT", "EST5EDT 2026-07-15T08:00:00-04:00")]
  [InlineData("", "UTC 2026-07-15T12:00:00+00:00")]
  [InlineData("Not/AZone", "UTC 2026-07-15T12:00:00+00:00")]
  public void TheTZVariable_NamesTheLocalZone(string tz, string expected)
  {
    if (Environment.GetEnvironmentVariable("TZ") is not null)
    {
      return;
    }

    const string source = """
      zones.local() -> here
      "2026-07-15T12:00:00Z" >> timestamps.parse >> expect("") -> t
      "{here.name} {t >> timestamps.format_local}" >> print
      """;
    Assert.Equal(expected, Lines(source, new Dictionary<string, string> { ["TZ"] = tz }).Single());
  }

  [Fact]
  public void TheTZVariable_MayNameAFile()
  {
    var path = "/usr/share/zoneinfo/Asia/Tokyo";
    if (Environment.GetEnvironmentVariable("TZ") is not null || !File.Exists(path))
    {
      return;
    }

    Assert.Equal("Asia/Tokyo", Lines("zones.local().name >> print", new Dictionary<string, string> { ["TZ"] = path }).Single());
  }

  [Fact]
  public void LocalTime_FollowsTheLocalZonesChanges()
  {
    if (Environment.GetEnvironmentVariable("TZ") is not null)
    {
      return;
    }

    const string source = """
      ["2026-01-15T12:00:00Z", "2026-07-15T12:00:00Z"] >> for text {
        text >> timestamps.parse >> expect("") -> t
        t >> timestamps.to_local -> local
        "{local >> date_times.format} {t >> timestamps.format_local} {(local >> timestamps.from_local) == t}" >> print
      }
      (dates.today() == dates.today_in(zones.local())) >> print
      """;
    Assert.Equal(
    [
      "2026-01-15T13:00:00 2026-01-15T13:00:00+01:00 true",
      "2026-07-15T14:00:00 2026-07-15T14:00:00+02:00 true",
      "true",
    ], Lines(source, new Dictionary<string, string> { ["TZ"] = "Europe/Stockholm" }));
  }

  [Fact]
  public void TheMachinesZone_IsTheOneDotNetSees()
  {
    if (Environment.GetEnvironmentVariable("TZ") is not null || TimeZoneInfo.Local.Id == "UTC")
    {
      return;
    }

    var id = TimeZoneInfo.Local.HasIanaId || !TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana)
      ? TimeZoneInfo.Local.Id
      : iana;
    var zone = TimeZoneInfo.FindSystemTimeZoneById(id);
    var offsets = Moments.Select(s =>
      ((long)zone.GetUtcOffset(DateTimeOffset.FromUnixTimeSeconds(s)).TotalSeconds).ToString(CultureInfo.InvariantCulture));
    Assert.Equal(offsets, Lines($"zones.local() -> here\n[{string.Join(", ", Moments)}] >> for s {{ (here >> zones.period_at(s)).offset_seconds >> print }}"));
  }

  [Fact]
  public void FixedZonesAndTzifData_AreMade()
  {
    const string source = """
      "2026-07-15T12:00:00Z" >> timestamps.parse >> expect("") -> t
      durations.minutes(-150) >> zones.fixed -> fixed
      "{fixed.name} {t >> timestamps.format_in(fixed)}" >> print
      zones.from_tzif("x", bytes("TZif")) >> print
      zones.from_tzif("x", bytes("not TZif at all, but long enough to have a header")) >> print
      ((zones.names() >> length) > 500) >> print
      zones.names() >> has("Europe/Stockholm") >> print
      ((zones.version() >> length) >= 5) >> print
      zones.utc.name >> print
      """;
    Assert.Equal(
    [
      "-02:30 2026-07-15T09:30:00-02:30",
      "Err(\"'x' isn't TZif time zone data\")",
      "Err(\"'x' isn't TZif time zone data\")",
      "true",
      "true",
      "true",
      "UTC",
    ], Lines(source));
  }

  private static bool HasDotNetZone(string name) => TimeZoneInfo.TryFindSystemTimeZoneById(name, out _);
}
