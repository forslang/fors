using System.Globalization;

namespace Fors.Tests;

// std.time: standard modules written in Fors as modules (their types and
// functions marked pub), one per type, over std.system's clock: timestamps,
// durations, dates, times and date_times. The calendar arithmetic is
// checked against .NET's own over thousands of days.
public class TimeTests
{
  // Every module, as a program using them all would start.
  private const string Uses =
    "use std.time.dates\nuse std.time.date_times\nuse std.time.durations\nuse std.time.times\nuse std.time.timestamps\n";

  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output);
    Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.Span.Start.Line}: {e.MessageWithHint}")));
    return output.ToString();
  }

  private static string[] Lines(string source) => Run(source).TrimEnd('\n').Split('\n');

  // Day numbers from 1970 across .NET's whole DateOnly range (years 1 to
  // 9999), with the edges around leap days and centuries.
  private static readonly long[] Days =
  [
    .. Enumerable.Range(-1900, 3801).Select(d => (long)d * 367 + d % 29),
    0, -1, 1, 59, 60, 365, 366, 10957, 11016, 11017, -719162, 2932896,
  ];

  [Fact]
  public void AddingDays_MatchesDotNet()
  {
    var source = Uses + $"[{string.Join(", ", Days)}] >> for n {{ dates.Date(year: 1970, month: 1, day: 1) "
                 + ">> dates.add_days(n) >> dates.format } >> for d { d >> print }";

    var expected = Days.Select(d => DateOnly.FromDayNumber(719162 + (int)d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    Assert.Equal(expected, Lines(source));
  }

  [Fact]
  public void Weekdays_MatchDotNet()
  {
    var sample = Days.Where((_, i) => i % 7 == 0).ToList();
    var source = Uses + $"[{string.Join(", ", sample)}] >> for n {{ dates.Date(year: 1970, month: 1, day: 1) "
                 + ">> dates.add_days(n) >> dates.weekday } >> for w { w >> print }";

    var expected = sample.Select(d => DateOnly.FromDayNumber(719162 + (int)d).DayOfWeek.ToString());

    Assert.Equal(expected, Lines(source));
  }

  [Fact]
  public void DaysBetween_CountsBothWays()
  {
    const string source = Uses + """
      dates.Date(year: 2026, month: 1, day: 1) -> a
      dates.Date(year: 2027, month: 1, day: 1) -> b
      dates.between(a, b) >> print
      dates.between(b, a) >> print
      dates.between(dates.Date(year: 1600, month: 3, day: 1), dates.Date(year: 2400, month: 3, day: 1)) >> print
      """;

    Assert.Equal(["365", "-365", "292194"], Lines(source));
  }

  [Theory]
  [InlineData("dates.new(2026, 11, 12)", "Ok(Date(year: 2026, month: 11, day: 12))")]
  [InlineData("dates.new(2024, 2, 29)", "Ok(Date(year: 2024, month: 2, day: 29))")]
  [InlineData("dates.new(2023, 2, 29)", "Err(\"2023-02-29 is not a date\")")]
  [InlineData("dates.new(1900, 2, 29)", "Err(\"1900-02-29 is not a date\")")]
  [InlineData("dates.new(2026, 13, 1)", "Err(\"2026-13-01 is not a date\")")]
  [InlineData("\"2026-11-12\" >> dates.parse", "Ok(Date(year: 2026, month: 11, day: 12))")]
  [InlineData("\"2026-11\" >> dates.parse", "Err(\"\\\"2026-11\\\" is not a date: write it as 2026-11-12\")")]
  [InlineData("\"2026-1x-12\" >> dates.parse", "Err(\"\\\"2026-1x-12\\\" is not a date: write it as 2026-11-12\")")]
  [InlineData("\"2026-1-2\" >> dates.parse", "Err(\"\\\"2026-1-2\\\" is not a date: write it as 2026-11-12\")")]
  [InlineData("\"2026-+1-+2\" >> dates.parse", "Err(\"\\\"2026-+1-+2\\\" is not a date: write it as 2026-11-12\")")]
  [InlineData("\"-0001-03-01\" >> dates.parse", "Ok(Date(year: -1, month: 3, day: 1))")]
  [InlineData("\"2026-04-31\" >> dates.parse", "Err(\"2026-04-31 is not a date\")")]
  public void Dates_AreCheckedWhenMade(string expression, string printed)
  {
    Assert.Equal($"{printed}\n", Run(Uses + $"{expression} >> print"));
  }

  [Theory]
  [InlineData("\"14:30\" >> times.parse", "Ok(Time(hour: 14, minute: 30, second: 0, nanosecond: 0))")]
  [InlineData("\"14:30:05.25\" >> times.parse ?>> times.format", "Ok(\"14:30:05.25\")")]
  [InlineData("\"00:00:00.000000001\" >> times.parse ?>> times.format", "Ok(\"00:00:00.000000001\")")]
  [InlineData("\"23:59:59\" >> times.parse ?>> times.format", "Ok(\"23:59:59\")")]
  [InlineData("\"24:00\" >> times.parse", "Err(\"\\\"24:00\\\" is not a time of day\")")]
  [InlineData("\"12:60\" >> times.parse", "Err(\"\\\"12:60\\\" is not a time of day\")")]
  [InlineData("\"14\" >> times.parse", "Err(\"\\\"14\\\" is not a time: write it as 14:30 or 14:30:05\")")]
  [InlineData("\"14:30:05.1234567890\" >> times.parse", "Err(\"\\\"1234567890\\\" is not a fraction of a second\")")]
  [InlineData("\"2026-11-12T14:30:00\" >> date_times.parse ?>> date_times.format", "Ok(\"2026-11-12T14:30:00\")")]
  [InlineData("\"2026-11-12 08:05\" >> date_times.parse ?>> date_times.format", "Ok(\"2026-11-12T08:05:00\")")]
  [InlineData("\"2026-11-12\" >> date_times.parse", "Err(\"\\\"2026-11-12\\\" is not a date and time: write it as 2026-11-12T14:30:00\")")]
  [InlineData("\"2026-02-30T10:00\" >> date_times.parse", "Err(\"2026-02-30 is not a date\")")]
  public void TimesAndDateTimes_Parse(string expression, string printed)
  {
    Assert.Equal($"{printed}\n", Run(Uses + $"{expression} >> print"));
  }

  [Theory]
  [InlineData("2026-11-12T14:30:00Z", "2026-11-12T14:30:00Z")]
  [InlineData("2026-11-12T15:30:00+01:00", "2026-11-12T14:30:00Z")]
  [InlineData("2026-11-12T09:00:00.5-05:30", "2026-11-12T14:30:00.5Z")]
  [InlineData("2026-01-01T00:30:00+01:00", "2025-12-31T23:30:00Z")]
  public void Timestamps_ParseWithTheirTimeZone(string text, string utc)
  {
    var expected = DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture);
    var nanoseconds = (expected.UtcTicks - DateTime.UnixEpoch.Ticks) * 100;

    Assert.Equal($"Ok({nanoseconds})\n",
      Run(Uses + $"\"{text}\" >> timestamps.parse ?>> then i {{ i.nanoseconds }} >> print"));
  }

  [Theory]
  [InlineData(0L, "1970-01-01T00:00:00Z")]
  [InlineData(1_762_957_800_000_000_000L, "2025-11-12T14:30:00Z")]
  [InlineData(1_762_957_800_250_000_000L, "2025-11-12T14:30:00.25Z")]
  [InlineData(-1L, "1969-12-31T23:59:59.999999999Z")]
  public void ATimestamp_FormatsInUtc(long nanoseconds, string formatted)
  {
    Assert.Equal($"{formatted}\n", Run($"std.time.timestamps.Timestamp(nanoseconds: {nanoseconds}) >> std.time.timestamps.format >> print"));
  }

  [Fact]
  public void ATimestamp_FormatsInLocalTime_WithTheMachinesOffset()
  {
    var offset = TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow);
    var sign = offset < TimeSpan.Zero ? "-" : "+";
    var expected = $"{sign}{offset.Duration():hh\\:mm}";

    Assert.EndsWith($"{expected}\n", Run("std.time.timestamps.now() >> std.time.timestamps.format_local >> print"));
  }

  // The usual form is read from its bytes and anything else the slow way;
  // both give .NET's moment, for every kind of fraction and offset.
  [Fact]
  public void Timestamps_ParseAsDotNetReadsThem()
  {
    var random = new Random(7);
    var texts = new List<string>();
    for (var i = 0; i < 400; i++)
    {
      var moment = new DateTime(1700, 1, 1).AddSeconds(random.NextDouble() * 17_000_000_000);
      var fraction = random.Next(4) switch
      {
        0 => "",
        1 => "." + random.Next(10),
        2 => "." + random.Next(1_000_000).ToString("D6"),
        _ => "." + random.Next(1_000_000_000).ToString("D9"),
      };
      var zone = random.Next(3) switch
      {
        0 => "Z",
        1 => $"+{random.Next(14):D2}:{random.Next(4) * 15:D2}",
        _ => $"-{random.Next(12):D2}:{random.Next(2) * 30:D2}",
      };
      var separator = random.Next(5) == 0 ? " " : "T";
      // without seconds, the slow way
      var time = random.Next(8) == 0 ? moment.ToString("HH:mm") : moment.ToString("HH:mm:ss") + fraction;
      texts.Add($"{moment:yyyy-MM-dd}{separator}{time}{zone}");
    }

    var source = Uses + "[" + string.Join(", ", texts.Select(t => $"\"{t}\"")) + "]"
                 + " >> for t { t >> timestamps.parse ?>> then i { i.nanoseconds } } >> for r { r >> print }";
    var expected = texts.Select(t =>
    {
      // .NET rounds a fraction to 7 digits, so it reads the whole seconds
      // and the fraction is counted from the text
      var digits = t.Contains('.') ? new string(t[(t.IndexOf('.') + 1)..].TakeWhile(char.IsAsciiDigit).ToArray()) : "";
      var whole = digits == "" ? t : t.Replace("." + digits, "");
      var parsed = DateTimeOffset.Parse(whole.Replace(' ', 'T'), CultureInfo.InvariantCulture);
      var nanos = digits == "" ? 0 : long.Parse(digits.PadRight(9, '0'));
      return $"Ok({(parsed.UtcTicks - DateTime.UnixEpoch.Ticks) * 100 + nanos})";
    });

    Assert.Equal(expected, Lines(source));
  }

  [Fact]
  public void FormattedTimestamps_ParseBackToTheSameMoment()
  {
    const string source = Uses + """
      timestamps.now() -> now
      ((now >> timestamps.format >> timestamps.parse) == Ok(now)) >> print
      ((now >> timestamps.format_local >> timestamps.parse) == Ok(now)) >> print
      """;

    Assert.Equal(["true", "true"], Lines(source));
  }

  [Theory]
  [InlineData("2026-11-12T14:30:00")]
  [InlineData("2026-11-12T14:30:00+0100")]
  public void ATimestampWithoutATimeZone_IsAnError(string text)
  {
    Assert.Equal(
      $"Err(\"\\\"{text}\\\" has no time zone: end it with Z for UTC, or an offset such as +01:00\")\n",
      Run(Uses + $"\"{text}\" >> timestamps.parse >> print"));
  }

  [Theory]
  [InlineData(2026, 2, 28)]
  [InlineData(2024, 2, 29)]
  [InlineData(2000, 2, 29)]
  [InlineData(1900, 2, 28)]
  [InlineData(2026, 4, 30)]
  [InlineData(2026, 12, 31)]
  [InlineData(2026, 13, 0)]
  public void DaysInMonth_KnowsLeapYears(int year, int month, int days)
  {
    Assert.Equal($"{days}\n", Run($"std.time.dates.days_in_month({year}, {month}) >> print"));
  }

  [Theory]
  [InlineData(0L)]
  [InlineData(-1L)]
  [InlineData(1_731_420_000_123_456_789L)]
  [InlineData(-9_000_000_000_000_000_000L + 1)]
  [InlineData(951_782_400_000_000_000L)]
  public void UtcDateTimes_MatchDotNet(long nanoseconds)
  {
    var source = Uses + $"timestamps.Timestamp(nanoseconds: {nanoseconds}) >> timestamps.to_utc -> dt\n"
                 + "dt >> date_times.format >> print\ndt >> timestamps.from_utc >> then i { i.nanoseconds } >> print";
    var ticks = Math.DivRem(nanoseconds, 100, out var rest);
    var expected = DateTime.UnixEpoch.AddTicks(ticks - (rest < 0 ? 1 : 0));
    var whole = expected.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
    var fraction = ((nanoseconds % 1_000_000_000 + 1_000_000_000) % 1_000_000_000).ToString("D9", CultureInfo.InvariantCulture);

    Assert.Equal([fraction == "000000000" ? whole : $"{whole}.{fraction}", $"{nanoseconds}"], Lines(source));
  }

  [Fact]
  public void LocalDateTimes_AndTimestamps_ConvertBothWays()
  {
    const string source = Uses + """
      timestamps.now() -> now
      ((now >> timestamps.to_local >> timestamps.from_local) == now) >> print
      ((now >> timestamps.to_utc >> timestamps.from_utc) == now) >> print
      timestamps.Timestamp(nanoseconds: 0) >> timestamps.to_local >> date_times.format >> print
      """;
    var offset = TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow);

    Assert.Equal(
      ["true", "true", DateTime.UnixEpoch.Add(offset).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)],
      Lines(source));
  }

  // Month ends, leap days and offsets both ways, against .NET's AddMonths,
  // which clamps a day the new month doesn't have the same way.
  private static readonly (int Year, int Month, int Day)[] MonthDates =
  [
    (2026, 1, 31), (2024, 1, 31), (2024, 2, 29), (2023, 3, 31), (2026, 12, 31), (2000, 5, 31), (1999, 8, 30),
    (2026, 11, 12), (1900, 1, 29),
  ];

  private static readonly int[] MonthSteps = [-25, -13, -12, -1, 0, 1, 2, 11, 12, 13, 49];

  [Fact]
  public void AddingMonths_MatchesDotNet()
  {
    var cases = MonthDates.SelectMany(d => MonthSteps.Select(n => (d.Year, d.Month, d.Day, n))).ToList();
    var source = Uses + string.Join("\n", cases.Select(c =>
      $"dates.Date(year: {c.Year}, month: {c.Month}, day: {c.Day}) >> dates.add_months({c.n}) >> dates.format >> print"));

    var expected = cases.Select(c =>
      new DateOnly(c.Year, c.Month, c.Day).AddMonths(c.n).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    Assert.Equal(expected, Lines(source));
  }

  [Theory]
  [InlineData(2024, 2, 29, 1, "2025-02-28")]
  [InlineData(2024, 2, 29, 4, "2028-02-29")]
  [InlineData(2026, 11, 12, -26, "2000-11-12")]
  public void AddingYears_KeepsTheDayWhenItCan(int year, int month, int day, int years, string expected)
  {
    Assert.Equal($"{expected}\n",
      Run($"std.time.dates.Date(year: {year}, month: {month}, day: {day}) >> std.time.dates.add_years({years}) >> std.time.dates.format >> print"));
  }

  [Theory]
  [InlineData(0L)]
  [InlineData(7_200_000_000_000L)]
  [InlineData(-172_800_000_000_000L)]
  [InlineData(86_399_999_999_999L)]
  [InlineData(1_000_000_000_000_000L)]
  public void ShiftingADateTime_MatchesDotNet(long nanoseconds)
  {
    var source = Uses + "std.time.dates.Date(year: 2026, month: 11, day: 12) >> date_times.at(times.Time(hour: 23, minute: 30, second: 0))"
                 + $" >> date_times.shift(durations.nanoseconds({nanoseconds})) >> date_times.format >> print";

    var expected = new DateTime(2026, 11, 12, 23, 30, 0).AddTicks(nanoseconds / 100);
    var fraction = (nanoseconds % 1_000_000_000 + 1_000_000_000) % 1_000_000_000;
    var text = expected.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
               + (fraction == 0 ? "" : "." + fraction.ToString("D9", CultureInfo.InvariantCulture).TrimEnd('0'));

    Assert.Equal($"{text}\n", Run(source));
  }

  [Fact]
  public void ADateTime_TakesCalendarStepsThroughItsDate()
  {
    const string source = Uses + """
      dates.Date(year: 2026, month: 1, day: 31) >> date_times.at(times.Time(hour: 9, minute: 0, second: 0)) -> dt
      dt with(date: dt.date >> dates.add_months(1)) >> date_times.format >> print
      """;

    Assert.Equal(["2026-02-28T09:00:00"], Lines(source));
  }

  [Fact]
  public void TimestampsAndDurations_AddAndTakeAway()
  {
    const string source = Uses + """
      timestamps.Timestamp(nanoseconds: 1000) >> timestamps.add(durations.nanoseconds(-400)) >> then t { t.nanoseconds } >> print
      durations.hours(2) >> durations.minus(durations.minutes(30)) >> durations.to_seconds >> print
      """;

    Assert.Equal(["600", "5400"], Lines(source));
  }

  [Fact]
  public void Durations_ConvertBothWays()
  {
    const string source = Uses + """
      durations.seconds(90) >> durations.to_milliseconds >> print
      durations.minutes(2) >> durations.plus(durations.seconds(30)) >> durations.to_seconds >> print
      durations.days(1) >> durations.to_seconds >> print
      durations.hours(-1) >> durations.to_seconds >> print
      timestamps.Timestamp(nanoseconds: 0) >> timestamps.add(durations.milliseconds(5)) >> then i { i.nanoseconds } >> print
      """;

    Assert.Equal(["90000", "150", "86400", "-3600", "5000000"], Lines(source));
  }

  [Fact]
  public void Now_AndToday_ComeFromTheClock()
  {
    var before = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100;
    var lines = Lines(Uses + "timestamps.now().nanoseconds >> print\ndates.today() >> dates.format >> print");
    var after = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100;

    Assert.InRange(long.Parse(lines[0], CultureInfo.InvariantCulture), before, after);
    Assert.Equal(DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), lines[1]);
  }

  [Fact]
  public void Since_MeasuresTimePassing()
  {
    Assert.Equal("true\n", Run(Uses + "timestamps.now() -> start\ndurations.sleep(durations.milliseconds(5))\n"
                               + "timestamps.since(start) >> durations.to_milliseconds >> then ms { ms >= 4 } >> print"));
  }

  [Fact]
  public void TheModules_AreUsedEveryWayOneOfTheProgramsOwnIs()
  {
    const string source = """
      use std.time.dates.{Date, weekday, Weekday}
      use std.time.dates -> d
      fn kind(day: Weekday): string {
        day >> match {
          Saturday { "weekend" }
          Sunday { "weekend" }
          Monday { "start" }
          Tuesday { "week" }
          Wednesday { "week" }
          Thursday { "week" }
          Friday { "week" }
        }
      }
      Date(year: 2026, month: 11, day: 14) >> weekday >> kind >> print
      std.time.dates.Date(year: 2026, month: 11, day: 16) >> d.weekday >> kind >> print
      d.Date(year: 2026, month: 11, day: 12) >> std.time.dates.month >> print
      (std.time.dates.November == (d.Date(year: 2026, month: 11, day: 1) >> d.month)) >> print
      """;

    Assert.Equal(["weekend", "start", "November", "true"], Lines(source));
  }

  // The example the split into modules was made for: a date-time takes
  // calendar steps by the same names a date does, in its own module.
  [Fact]
  public void ADateAndADateTime_AddDaysByTheSameName_InTheirOwnModules()
  {
    const string source = """
      use std.time.dates
      use std.time.date_times
      use std.time.timestamps
      timestamps.Timestamp(nanoseconds: 0) >> timestamps.to_utc >> date_times.add_days(1) >> date_times.format >> print
      dates.Date(year: 1970, month: 1, day: 1) >> dates.add_days(1) >> dates.format >> print
      """;

    Assert.Equal(["1970-01-02T00:00:00", "1970-01-02"], Lines(source));
  }

  [Theory]
  [InlineData("times.new(14, 30, 5)", "Ok(Time(hour: 14, minute: 30, second: 5, nanosecond: 0))")]
  [InlineData("times.new(24, 0, 0)", "Err(\"24:00:00 is not a time of day\")")]
  [InlineData("times.new(9, 60, 0)", "Err(\"09:60:00 is not a time of day\")")]
  public void Times_AreCheckedWhenMade(string expression, string printed)
  {
    Assert.Equal($"{printed}\n", Run(Uses + $"{expression} >> print"));
  }

  [Fact]
  public void Midnight_StartsADay()
  {
    const string source = Uses + """
      times.midnight >> times.format >> print
      dates.Date(year: 2026, month: 11, day: 19) >> date_times.start_of_day >> date_times.format >> print
      """;

    Assert.Equal(["00:00:00", "2026-11-19T00:00:00"], Lines(source));
  }

  // A date is a whole day; with a time of day and a zone it becomes a moment.
  [Fact]
  public void ADate_BecomesAMoment_AtTheStartOfItsLocalDay()
  {
    const string source = Uses + """
      dates.Date(year: 2026, month: 11, day: 19) >> date_times.start_of_day >> timestamps.from_local
        >> then t { t.nanoseconds } >> print
      """;
    var offset = TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow);
    var expected = (new DateTime(2026, 11, 19) - offset - DateTime.UnixEpoch).Ticks * 100;

    Assert.Equal([$"{expected}"], Lines(source));
  }

  [Fact]
  public void UnixDays_GoBothWays()
  {
    const string source = Uses + """
      dates.Date(year: 1970, month: 1, day: 1) >> dates.to_unix_days >> print
      dates.Date(year: 2000, month: 3, day: 1) >> dates.to_unix_days >> print
      -1 >> dates.from_unix_days >> dates.format >> print
      """;

    Assert.Equal(["0", "11017", "1969-12-31"], Lines(source));
  }

  [Fact]
  public void APrivateHelper_StaysPrivate()
  {
    var error = Assert.Single(Pipeline.Compile(Uses + "dates.floor_div(7, 2) >> print").Diagnostics);

    Assert.Equal("'floor_div' is private in std.time.dates", error.Message);
  }

  [Fact]
  public void TheEditor_KnowsTheModulesNames()
  {
    var analysis = Pipeline.Analyze(Uses + "dates.today() >> dates.format -> today");

    Assert.Contains(analysis.ModuleMembers, m => m is { Prefix: "dates", Name: "Date" });
    Assert.Contains(analysis.ModuleMembers, m => m is { Prefix: "dates", Name: "add_days" });
    Assert.DoesNotContain(analysis.ModuleMembers, m => m.Name == "floor_div");
    Assert.Equal("string", analysis.Symbols.Single(s => s.Name == "today" && s.Kind == SymbolKind.Variable).Type);
  }

  // Every time type is ordered: dates, times, date-times, timestamps and
  // durations by when they are, weekdays and months in the calendar's order.
  [Fact]
  public void TheTimeTypes_AreOrdered()
  {
    const string code = """
      use std.time.{dates, date_times, times, durations, timestamps}
      use std.lists
      dates.new(2026, 3, 1) ?? dates.today() -> a
      dates.new(2025, 12, 31) ?? dates.today() -> b
      (a > b) >> print
      [a, b] >> lists.sort >> lists.first ?>> dates.format >> print
      [dates.Friday, dates.Monday, dates.Sunday] >> lists.max >> print
      [dates.March, dates.January] >> lists.min >> print
      (durations.seconds(59) < durations.minutes(1)) >> print
      (times.midnight < Time(hour: 0, minute: 0, second: 0, nanosecond: 1)) >> print
      (date_times.at(b, Time(hour: 23, minute: 59, second: 59)) < date_times.at(a, times.midnight)) >> print
      (timestamps.from_utc(date_times.at(b, times.midnight)) < timestamps.from_utc(date_times.at(a, times.midnight)))
        >> print
      """;

    Assert.Equal(["true", "2025-12-31", "Sunday", "January", "true", "true", "true", "true"],
      Lines(code.Replace("Time(", "times.Time(")));
  }

  // Parsing gives an Err for any text, never stops the program.
  [Theory]
  [InlineData("abc", "has no time zone")]
  [InlineData("", "has no time zone")]
  [InlineData("Z", "is not a date and time")]
  [InlineData("2026-11-12T14:30:00+0x:00", "has no time zone")]
  [InlineData("2026-11-12T14:30:00+99:99", "has an offset of more than a day")]
  [InlineData("3000-01-01T00:00:00Z", "is outside what a Timestamp holds")]
  [InlineData("1600-01-01T00:00:00+01:00", "is outside what a Timestamp holds")]
  [InlineData("99999999-01-01T00:00:00Z", "is outside what a Timestamp holds")]
  public void ParsingATimestamp_GivesAnErr(string text, string message)
  {
    var printed = Run($"{Uses}\"{text}\" >> timestamps.parse >> print").TrimEnd('\n');

    Assert.StartsWith("Err(", printed);
    Assert.Contains(message, printed);
  }

  // The first and last moments a Timestamp holds format and parse back.
  [Theory]
  [InlineData("-9223372036854775807 - 1")]
  [InlineData("9223372036854775807")]
  [InlineData("-1")]
  [InlineData("0")]
  public void TheEdgesOfATimestamp_RoundTrip(string nanoseconds)
  {
    var code = $"{Uses}use std.time.timestamps.Timestamp\nTimestamp(nanoseconds: {nanoseconds}) -> t\n"
               + "(t >> timestamps.format >> timestamps.parse == Ok(t)) >> print";

    Assert.Equal(["true"], Lines(code));
  }

  [Fact]
  public void ADateBeforeYearOne_RoundTrips()
  {
    Assert.Equal(["Ok(Date(year: -1, month: 3, day: 1))", "Ok(Date(year: -12345, month: 12, day: 31))"],
      Lines($"{Uses}use std.time.dates.Date\n"
            + "Date(year: -1, month: 3, day: 1) >> dates.format >> dates.parse >> print\n"
            + "Date(year: -12345, month: 12, day: 31) >> dates.format >> dates.parse >> print"));
  }

  [Fact]
  public void ShiftingByManyDays_Works()
  {
    Assert.Equal(["2163-10-05T00:00:00", "1889-12-20T00:00:00"],
      Lines($"{Uses}\"2026-11-12T00:00:00\" >> date_times.parse ?? todo(\"\") -> dt\n"
            + "dt >> date_times.shift(durations.days(50000)) >> date_times.format >> print\n"
            + "dt >> date_times.shift(durations.days(-50000)) >> date_times.format >> print"));
  }
}
