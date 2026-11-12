using System.Globalization;

namespace Fors.Tests;

// std.time: a standard module written in Fors as a module (its types and
// functions marked pub), over std.system's clock. Its calendar arithmetic
// is checked against .NET's own over thousands of days.
public class TimeTests
{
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
    var source = $"use std.time\n[{string.Join(", ", Days)}] >> for n {{ time.Date(year: 1970, month: 1, day: 1) "
                 + ">> time.add_days(n) >> time.format_date } >> for d { d >> print }";

    var expected = Days.Select(d => DateOnly.FromDayNumber(719162 + (int)d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    Assert.Equal(expected, Lines(source));
  }

  [Fact]
  public void Weekdays_MatchDotNet()
  {
    var sample = Days.Where((_, i) => i % 7 == 0).ToList();
    var source = $"use std.time\n[{string.Join(", ", sample)}] >> for n {{ time.Date(year: 1970, month: 1, day: 1) "
                 + ">> time.add_days(n) >> time.weekday } >> for w { w >> print }";

    var expected = sample.Select(d => DateOnly.FromDayNumber(719162 + (int)d).DayOfWeek.ToString());

    Assert.Equal(expected, Lines(source));
  }

  [Fact]
  public void DaysBetween_CountsBothWays()
  {
    const string source = """
      use std.time
      time.Date(year: 2026, month: 1, day: 1) -> a
      time.Date(year: 2027, month: 1, day: 1) -> b
      time.days_between(a, b) >> print
      time.days_between(b, a) >> print
      time.days_between(time.Date(year: 1600, month: 3, day: 1), time.Date(year: 2400, month: 3, day: 1)) >> print
      """;

    Assert.Equal(["365", "-365", "292194"], Lines(source));
  }

  [Theory]
  [InlineData("time.date(2026, 11, 12)", "Ok(Date(year: 2026, month: 11, day: 12))")]
  [InlineData("time.date(2024, 2, 29)", "Ok(Date(year: 2024, month: 2, day: 29))")]
  [InlineData("time.date(2023, 2, 29)", "Err(\"2023-02-29 is not a date\")")]
  [InlineData("time.date(1900, 2, 29)", "Err(\"1900-02-29 is not a date\")")]
  [InlineData("time.date(2026, 13, 1)", "Err(\"2026-13-01 is not a date\")")]
  [InlineData("\"2026-11-12\" >> time.parse_date", "Ok(Date(year: 2026, month: 11, day: 12))")]
  [InlineData("\"2026-11\" >> time.parse_date", "Err(\"\\\"2026-11\\\" is not a date: write it as 2026-11-12\")")]
  [InlineData("\"2026-1x-12\" >> time.parse_date", "Err(\"can't convert \\\"1x\\\" to int\")")]
  [InlineData("\"2026-04-31\" >> time.parse_date", "Err(\"2026-04-31 is not a date\")")]
  public void Dates_AreCheckedWhenMade(string expression, string printed)
  {
    Assert.Equal($"{printed}\n", Run($"use std.time\n{expression} >> print"));
  }

  [Theory]
  [InlineData("\"14:30\" >> time.parse_time", "Ok(TimeOfDay(hour: 14, minute: 30, second: 0, nanosecond: 0))")]
  [InlineData("\"14:30:05.25\" >> time.parse_time ?>> time.format_time", "Ok(\"14:30:05.25\")")]
  [InlineData("\"00:00:00.000000001\" >> time.parse_time ?>> time.format_time", "Ok(\"00:00:00.000000001\")")]
  [InlineData("\"23:59:59\" >> time.parse_time ?>> time.format_time", "Ok(\"23:59:59\")")]
  [InlineData("\"24:00\" >> time.parse_time", "Err(\"\\\"24:00\\\" is not a time of day\")")]
  [InlineData("\"12:60\" >> time.parse_time", "Err(\"\\\"12:60\\\" is not a time of day\")")]
  [InlineData("\"14\" >> time.parse_time", "Err(\"\\\"14\\\" is not a time: write it as 14:30 or 14:30:05\")")]
  [InlineData("\"14:30:05.1234567890\" >> time.parse_time", "Err(\"\\\"1234567890\\\" is not a fraction of a second\")")]
  [InlineData("\"2026-11-12T14:30:00\" >> time.parse_date_time ?>> time.format_date_time", "Ok(\"2026-11-12T14:30:00\")")]
  [InlineData("\"2026-11-12 08:05\" >> time.parse_date_time ?>> time.format_date_time", "Ok(\"2026-11-12T08:05:00\")")]
  [InlineData("\"2026-11-12\" >> time.parse_date_time", "Err(\"\\\"2026-11-12\\\" is not a date and time: write it as 2026-11-12T14:30:00\")")]
  [InlineData("\"2026-02-30T10:00\" >> time.parse_date_time", "Err(\"2026-02-30 is not a date\")")]
  public void TimesAndDateTimes_Parse(string expression, string printed)
  {
    Assert.Equal($"{printed}\n", Run($"use std.time\n{expression} >> print"));
  }

  [Theory]
  [InlineData("2026-11-12T14:30:00Z", "2026-11-12T14:30:00Z")]
  [InlineData("2026-11-12T15:30:00+01:00", "2026-11-12T14:30:00Z")]
  [InlineData("2026-11-12T09:00:00.5-05:30", "2026-11-12T14:30:00.5Z")]
  [InlineData("2026-01-01T00:30:00+01:00", "2025-12-31T23:30:00Z")]
  public void Instants_ParseWithTheirTimeZone(string text, string utc)
  {
    var expected = DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture);
    var nanoseconds = (expected.UtcTicks - DateTime.UnixEpoch.Ticks) * 100;

    Assert.Equal($"Ok({nanoseconds})\n",
      Run($"use std.time\n\"{text}\" >> time.parse_timestamp ?>> then i {{ i.nanoseconds }} >> print"));
  }

  [Theory]
  [InlineData(0L, "1970-01-01T00:00:00Z")]
  [InlineData(1_762_957_800_000_000_000L, "2025-11-12T14:30:00Z")]
  [InlineData(1_762_957_800_250_000_000L, "2025-11-12T14:30:00.25Z")]
  [InlineData(-1L, "1969-12-31T23:59:59.999999999Z")]
  public void ATimestamp_FormatsInUtc(long nanoseconds, string formatted)
  {
    Assert.Equal($"{formatted}\n", Run($"std.time.Timestamp(nanoseconds: {nanoseconds}) >> std.time.format_timestamp >> print"));
  }

  [Fact]
  public void ATimestamp_FormatsInLocalTime_WithTheMachinesOffset()
  {
    var offset = TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow);
    var sign = offset < TimeSpan.Zero ? "-" : "+";
    var expected = $"{sign}{offset.Duration():hh\\:mm}";

    Assert.EndsWith($"{expected}\n", Run("std.time.now() >> std.time.format_local_timestamp >> print"));
  }

  [Fact]
  public void FormattedInstants_ParseBackToTheSameMoment()
  {
    const string source = """
      use std.time
      time.now() -> now
      ((now >> time.format_timestamp >> time.parse_timestamp) == Ok(now)) >> print
      ((now >> time.format_local_timestamp >> time.parse_timestamp) == Ok(now)) >> print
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
      Run($"use std.time\n\"{text}\" >> time.parse_timestamp >> print"));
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
    Assert.Equal($"{days}\n", Run($"std.time.days_in_month({year}, {month}) >> print"));
  }

  [Theory]
  [InlineData(0L)]
  [InlineData(-1L)]
  [InlineData(1_731_420_000_123_456_789L)]
  [InlineData(-9_000_000_000_000_000_000L + 1)]
  [InlineData(951_782_400_000_000_000L)]
  public void UtcDateTimes_MatchDotNet(long nanoseconds)
  {
    var source = $"use std.time\ntime.Timestamp(nanoseconds: {nanoseconds}) >> time.utc_date_time -> dt\n"
                 + "dt >> time.format_date_time >> print\ndt >> time.utc_timestamp >> then i { i.nanoseconds } >> print";
    var ticks = Math.DivRem(nanoseconds, 100, out var rest);
    var expected = DateTime.UnixEpoch.AddTicks(ticks - (rest < 0 ? 1 : 0));
    var whole = expected.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
    var fraction = ((nanoseconds % 1_000_000_000 + 1_000_000_000) % 1_000_000_000).ToString("D9", CultureInfo.InvariantCulture);

    Assert.Equal([fraction == "000000000" ? whole : $"{whole}.{fraction}", $"{nanoseconds}"], Lines(source));
  }

  [Fact]
  public void LocalDateTimes_AndTimestamps_ConvertBothWays()
  {
    const string source = """
      use std.time
      time.now() -> now
      ((now >> time.local_date_time >> time.local_timestamp) == now) >> print
      ((now >> time.utc_date_time >> time.utc_timestamp) == now) >> print
      time.Timestamp(nanoseconds: 0) >> time.local_date_time >> time.format_date_time >> print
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
    var source = "use std.time\n" + string.Join("\n", cases.Select(c =>
      $"time.Date(year: {c.Year}, month: {c.Month}, day: {c.Day}) >> time.add_months({c.n}) >> time.format_date >> print"));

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
      Run($"std.time.Date(year: {year}, month: {month}, day: {day}) >> std.time.add_years({years}) >> std.time.format_date >> print"));
  }

  [Theory]
  [InlineData(0L)]
  [InlineData(7_200_000_000_000L)]
  [InlineData(-172_800_000_000_000L)]
  [InlineData(86_399_999_999_999L)]
  [InlineData(1_000_000_000_000_000L)]
  public void ShiftingADateTime_MatchesDotNet(long nanoseconds)
  {
    var source = "use std.time\nstd.time.Date(year: 2026, month: 11, day: 12) >> time.at(time.TimeOfDay(hour: 23, minute: 30, second: 0))"
                 + $" >> time.shift(time.nanoseconds({nanoseconds})) >> time.format_date_time >> print";

    var expected = new DateTime(2026, 11, 12, 23, 30, 0).AddTicks(nanoseconds / 100);
    var fraction = (nanoseconds % 1_000_000_000 + 1_000_000_000) % 1_000_000_000;
    var text = expected.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
               + (fraction == 0 ? "" : "." + fraction.ToString("D9", CultureInfo.InvariantCulture).TrimEnd('0'));

    Assert.Equal($"{text}\n", Run(source));
  }

  [Fact]
  public void ADateTime_TakesCalendarStepsThroughItsDate()
  {
    const string source = """
      use std.time
      time.Date(year: 2026, month: 1, day: 31) >> time.at(time.TimeOfDay(hour: 9, minute: 0, second: 0)) -> dt
      dt with(date: dt.date >> time.add_months(1)) >> time.format_date_time >> print
      """;

    Assert.Equal(["2026-02-28T09:00:00"], Lines(source));
  }

  [Fact]
  public void TimestampsAndDurations_AddAndTakeAway()
  {
    const string source = """
      use std.time
      time.Timestamp(nanoseconds: 1000) >> time.add(time.nanoseconds(-400)) >> then t { t.nanoseconds } >> print
      time.hours(2) >> time.minus(time.minutes(30)) >> time.to_seconds >> print
      """;

    Assert.Equal(["600", "5400"], Lines(source));
  }

  [Fact]
  public void Durations_ConvertBothWays()
  {
    const string source = """
      use std.time
      time.seconds(90) >> time.to_milliseconds >> print
      time.minutes(2) >> time.plus(time.seconds(30)) >> time.to_seconds >> print
      time.days(1) >> time.to_seconds >> print
      time.hours(-1) >> time.to_seconds >> print
      time.Timestamp(nanoseconds: 0) >> time.add(time.milliseconds(5)) >> then i { i.nanoseconds } >> print
      """;

    Assert.Equal(["90000", "150", "86400", "-3600", "5000000"], Lines(source));
  }

  [Fact]
  public void Now_AndToday_ComeFromTheClock()
  {
    var before = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100;
    var lines = Lines("use std.time\ntime.now().nanoseconds >> print\ntime.today() >> time.format_date >> print");
    var after = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100;

    Assert.InRange(long.Parse(lines[0], CultureInfo.InvariantCulture), before, after);
    Assert.Equal(DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), lines[1]);
  }

  [Fact]
  public void Since_MeasuresTimePassing()
  {
    Assert.Equal("true\n", Run("use std.time\ntime.now() -> start\ntime.sleep(time.milliseconds(5))\n"
                               + "time.since(start) >> time.to_milliseconds >> then ms { ms >= 4 } >> print"));
  }

  [Fact]
  public void TheModule_IsUsedEveryWayOneOfTheProgramsOwnIs()
  {
    const string source = """
      use std.time.{Date, weekday, Weekday}
      use std.time -> t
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
      std.time.Date(year: 2026, month: 11, day: 16) >> t.weekday >> kind >> print
      t.Date(year: 2026, month: 11, day: 12) >> std.time.month_of >> print
      """;

    Assert.Equal(["weekend", "start", "November"], Lines(source));
  }

  [Fact]
  public void APrivateHelper_StaysPrivate()
  {
    var error = Assert.Single(Pipeline.Compile("use std.time\ntime.floor_div(7, 2) >> print").Diagnostics);

    Assert.Equal("'floor_div' is private in std.time", error.Message);
  }

  [Fact]
  public void ATimeProgram_RunsTheSame_FromABuiltFile()
  {
    const string source = "use std.time\ntime.Date(year: 2026, month: 12, day: 1) >> time.add_days(24) >> time.format_date >> print";
    var built = Pipeline.Build(source, "time.fors");
    Assert.Empty(built.Diagnostics);
    var output = new StringWriter { NewLine = "\n" };

    Pipeline.RunBytecode(built.Bytes, output);

    Assert.Equal("2026-12-25\n", output.ToString());
  }

  [Fact]
  public void TheEditor_KnowsTheModulesNames()
  {
    var analysis = Pipeline.Analyze("use std.time\ntime.today() >> time.format_date -> today");

    Assert.Contains(analysis.ModuleMembers, m => m is { Prefix: "time", Name: "Date" });
    Assert.Contains(analysis.ModuleMembers, m => m is { Prefix: "time", Name: "add_days" });
    Assert.DoesNotContain(analysis.ModuleMembers, m => m.Name == "floor_div");
    Assert.Equal("string", analysis.Symbols.Single(s => s.Name == "today" && s.Kind == SymbolKind.Variable).Type);
  }
}
