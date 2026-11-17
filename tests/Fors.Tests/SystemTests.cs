using Fors.Runtime;

namespace Fors.Tests;

// std.system: the operating system's primitives, only for the standard
// library, under std.io.console's read_line and std.env, which are written in Fors.
public class SystemTests
{
  private static string Run(string source, TextReader? input = null, IReadOnlyList<string>? arguments = null)
  {
    var output = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run(source, output, input: input, arguments: arguments));
    return output.ToString();
  }

  private static Value Call(string name, params Value[] arguments)
  {
    var native = Builtins.Functions.Single(f => f.Module == Modules.System && f.Name == name);
    var context = new NativeContext(TextWriter.Null, TextWriter.Null, Span.Empty(new Position(0, 1, 1)));
    return native.Implementation(context, arguments);
  }

  [Theory]
  [InlineData("use std.system\n1 >> print")]
  [InlineData("use std.system.fail\n1 >> print")]
  [InlineData("std.system.clock_nanoseconds() >> print")]
  [InlineData("fn f(): int { std.system.monotonic_nanoseconds() }\nf() >> print")]
  [InlineData("[1] >> std.lists.map(fn(x) { std.system.utc_offset_seconds() }) >> print")]
  public void AProgram_CantUseStdSystem(string source)
  {
    var error = Assert.Single(Pipeline.Compile(source).Diagnostics, d => d.Message.Contains("std.system"));

    Assert.Equal("'std.system' is only for the standard library (use what is built on it, such as std.io.console.read_line "
                 + "or std.env.get)", error.MessageWithHint);
  }

  // std.env is made only of functions written in Fors, which are compiled
  // in when the program names them; the module itself always exists.
  [Theory]
  [InlineData("use std.env")]
  [InlineData("use std.env -> e")]
  [InlineData("use std.env.{arguments}\nfn f(): [string] { arguments() }")]
  [InlineData("use std.io.console\nfn f(): string? { console.read_line() }")]
  public void AModuleOfFunctionsWrittenInFors_CanBeUsed(string source)
  {
    Assert.Empty(Pipeline.Compile(source).Diagnostics);
  }

  [Fact]
  public void ReadLine_ReadsTheInput_ThenGivesNone()
  {
    const string source = "use std.io.console\n0..3 >> for _ { console.read_line() ?? \"(end)\" } >> print";

    Assert.Equal("[\"first\", \"second\", \"(end)\"]\n", Run(source, new StringReader("first\nsecond\n")));
  }

  [Fact]
  public void ReadLine_WithoutInput_GivesNone()
  {
    Assert.Equal("none\n", Run("use std.io.console\nconsole.read_line() >> print"));
  }

  [Fact]
  public void ReadLine_WritesThePromptFirst()
  {
    var output = new FlushRecorder();
    Pipeline.Run("use std.io.console\n\"name? \" >> write\nconsole.read_line() >> print", output, input: new StringReader("x\n"));

    Assert.Equal("name? ", output.AtFirstFlush);
  }

  private sealed class FlushRecorder : StringWriter
  {
    public string? AtFirstFlush { get; private set; }

    public override void Flush()
    {
      AtFirstFlush ??= ToString();
      base.Flush();
    }
  }

  [Fact]
  public void Arguments_AreThoseGivenAfterTheFile()
  {
    Assert.Equal("[\"input.txt\", \"2\"]\n[]\n",
      Run("use std.env\nenv.arguments() >> print", arguments: ["input.txt", "2"]) + Run("std.env.arguments() >> print"));
  }

  [Fact]
  public void AnEnvironmentVariable_IsReadOrNone()
  {
    var name = $"FORS_TEST_{Guid.NewGuid():N}";
    Environment.SetEnvironmentVariable(name, "set");
    try
    {
      Assert.Equal("set\nnone\n", Run($"use std.env\n\"{name}\" >> env.get >> print\n\"{name}_NOT\" >> env.get >> print"));
    }
    finally
    {
      Environment.SetEnvironmentVariable(name, null);
    }
  }

  [Fact]
  public void TheClock_IsNanosecondsSince1970()
  {
    var before = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100;
    var clock = Call("clock_nanoseconds").AsInt;
    var after = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100;

    Assert.InRange(clock, before, after);
  }

  [Fact]
  public void TheMonotonicClock_NeverGoesBack()
  {
    var first = Call("monotonic_nanoseconds").AsInt;
    Call("sleep_nanoseconds", Value.Int(2_000_000));
    var second = Call("monotonic_nanoseconds").AsInt;

    Assert.True(second - first >= 1_000_000, $"{second - first} ns passed");
  }

  [Fact]
  public void TheUtcOffset_IsTheMachines()
  {
    Assert.Equal((long)TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow).TotalSeconds, Call("utc_offset_seconds").AsInt);
  }

  [Fact]
  public void SleepingANegativeTime_IsAnError()
  {
    Assert.Equal("can't sleep a negative time, -1 nanoseconds",
      Assert.Throws<RuntimeError>(() => Call("sleep_nanoseconds", Value.Int(-1))).Message);
  }

  [Fact]
  public void Fail_StopsWithItsMessage()
  {
    Assert.Equal("out of fuel", Assert.Throws<RuntimeError>(() => Call("fail", Value.String("out of fuel"))).Message);
  }
}
