namespace Fors.Tests;

// std.log: levels, named loggers and the levels LOG_LEVEL gives them,
// fields of any JSON-able type, text and JSON lines, and the sinks. The
// default logger reads the process's environment, which tests share, so
// these use loggers of their own (http.logged covers the default one).
public class LogTests
{
  private const string Uses = "use std.log\nuse std.log.{Logger, Entry}\nuse std.time.timestamps.Timestamp\n";

  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(Uses + source, output);
    Assert.Empty(errors);
    return output.ToString().Replace("\r\n", "\n");
  }

  // An entry at a fixed moment, 2026-12-11T10:15:02.004Z.
  private const string AnEntry = """
    Entry(time: Timestamp(nanoseconds: 1796984102004000000), level: log.Info, logger: "smhi.client",
      message: "cache miss", fields: [log.field("url", "https://x.se/a b"), log.field("status", 200),
      log.field("ok", true), log.field("ms", 1.5), log.field("tags", ["a", "b"]), log.field("plain", "yes")]) -> entry

    """;

  [Fact]
  public void AnEntry_IsWrittenAsText()
  {
    Assert.Equal(
      "2026-12-11T10:15:02.004Z INFO  smhi.client: cache miss url=\"https://x.se/a b\" status=200 ok=true ms=1.5 tags=[\"a\",\"b\"] plain=yes\n"
      + "INFO  smhi.client: cache miss url=\"https://x.se/a b\" status=200 ok=true ms=1.5 tags=[\"a\",\"b\"] plain=yes\n",
      Run(AnEntry + """
        entry >> log.text(true) >> print
        entry >> log.text(false) >> print
        """));
  }

  [Fact]
  public void AnEntry_IsWrittenAsOneJsonObject_ItsFieldsInOrder()
  {
    Assert.Equal(
      """{"time":"2026-12-11T10:15:02.004Z","level":"info","logger":"smhi.client","msg":"cache miss","url":"https://x.se/a b","status":200,"ok":true,"ms":1.5,"tags":["a","b"],"plain":"yes"}"""
      + "\n",
      Run(AnEntry + "entry >> log.json_line(true) >> print"));
  }

  [Theory]
  [InlineData("", "Info", "[]")]
  [InlineData("debug", "Debug", "[]")]
  [InlineData("WARNING", "Warn", "[]")]
  [InlineData("off", "Off", "[]")]
  [InlineData("info,smhi=debug, sluss = error", "Info", "[(\"smhi\", Debug), (\"sluss\", Error)]")]
  [InlineData("loud,smhi=chatty,trace", "Trace", "[]")]
  public void LogLevel_IsReadAsALevelAndLevelsForNames(string text, string level, string rules)
  {
    Assert.Equal($"({level}, {rules})\n", Run($"\"{text}\" >> log.rules_of >> print"));
  }

  // A name takes the level of the most specific rule for it, or the level
  // of the logger it comes from.
  [Fact]
  public void ANamedLogger_TakesTheMostSpecificRule()
  {
    Assert.Equal("smhi Debug\nsmhi.client Error\nsmhi.other Debug\nsmhiclient Warn\nnominatim Warn\n", Run("""
      "warn,smhi=debug,smhi.client=error" >> log.rules_of -> (level, rules)
      Logger(level: level, rules: rules) -> root
      root >> log.named("smhi") -> smhi
      [smhi, smhi >> log.named("client"), smhi >> log.named("other"), root >> log.named("smhiclient"),
        root >> log.named("nominatim")] >> for l { "{l.name} {l.level}" >> print }
      """));
  }

  [Fact]
  public void ALogger_WritesOnlyItsLevelAndMoreImportantOnes_WithItsFields()
  {
    Assert.Equal("WARN  a: two request=7 extra=1\nERROR a: three request=7\n", Run("""
      Logger(level: log.Warn, sink: log.Stdout, time: false) >> log.named("a")
        >> log.with_fields([log.field("request", 7)]) -> logger
      logger >> log.log(log.Info, "one", [])
      logger >> log.log(log.Warn, "two", [log.field("extra", 1)])
      logger >> log.log(log.Error, "three", [])
      logger >> log.log(log.Off, "never", [])
      """));
  }

  [Fact]
  public void Enabled_SaysWhetherALevelIsWritten()
  {
    Assert.Equal("[false, true, true, false]\n", Run("""
      Logger(level: log.Info) -> logger
      [log.Debug, log.Info, log.Error, log.Off] >> for l { logger >> log.enabled(l) } >> print
      """));
  }

  // A function sink gets each entry; here it sends them to a channel.
  [Fact]
  public void AFunctionSink_GetsTheEntries()
  {
    Assert.Equal("[\"one\", \"two\"]\n", Run("""
      use std.tasks
      tasks.channel() -> (out, inbox)
      Logger(sink: log.To(fn(e: Entry) { out >> tasks.send(e.message) })) -> logger
      logger >> log.log(log.Info, "one", [])
      logger >> log.log(log.Debug, "hidden", [])
      logger >> log.log(log.Error, "two", [])
      out >> tasks.close
      inbox >> for m { m } >> print
      """));
  }

  [Fact]
  public void AFileSink_AppendsALineAnEntry()
  {
    var file = Path.Combine(Path.GetTempPath(), $"fors-log-{Guid.NewGuid():N}.log");
    try
    {
      Run($$"""
        Logger(sink: log.File("{{file.Replace("\\", "/")}}"), format: log.Json, time: false) -> logger
        logger >> log.log(log.Info, "one", [])
        logger >> log.log(log.Warn, "two", [log.field("n", 2)])
        """);
      Assert.Equal("{\"level\":\"info\",\"msg\":\"one\"}\n{\"level\":\"warn\",\"msg\":\"two\",\"n\":2}\n",
        File.ReadAllText(file));
    }
    finally
    {
      File.Delete(file);
    }
  }

  // The default logger writes to stderr, info and more important by
  // default (the tests' environment sets no LOG_LEVEL).
  [Fact]
  public void TheDefaultLogger_WritesInfoAndUpToStderr()
  {
    var output = new StringWriter { NewLine = "\n" };
    var error = new StringWriter { NewLine = "\n" };
    if (Environment.GetEnvironmentVariable("LOG_LEVEL") is not null || Environment.GetEnvironmentVariable("LOG_FORMAT") is not null)
    {
      return;
    }

    Assert.Empty(Pipeline.Run(Uses + """
      "hidden" >> log.debug
      "started" >> log.info_with([log.field("port", 8080)])
      "careful" >> log.warn
      """, output, error));
    Assert.Equal("", output.ToString());
    Assert.Matches(@"^\S+ INFO  started port=8080\n\S+ WARN  careful\n$", error.ToString().Replace("\r\n", "\n"));
  }
}
