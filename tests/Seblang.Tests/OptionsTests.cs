using Seblang.Cli;

namespace Seblang.Tests;

public class OptionsTests
{
  private static Options Parse(params string[] args)
  {
    Assert.True(Options.TryParse(args, out var options, out var error), error);
    return options;
  }

  private static string Error(params string[] args)
  {
    Assert.False(Options.TryParse(args, out var options, out var error));
    Assert.Null(options);
    return error;
  }

  [Fact]
  public void FileAlone_HasNoDump()
  {
    Assert.Equal(new Options("a.sl", DumpKind.None), Parse("a.sl"));
  }

  [Theory]
  [InlineData("--tokens", DumpKind.Tokens)]
  [InlineData("--ast", DumpKind.Ast)]
  [InlineData("--bytecode", DumpKind.Bytecode)]
  public void DumpFlag_WorksBeforeOrAfterTheFile(string flag, DumpKind kind)
  {
    Assert.Equal(new Options("a.sl", kind), Parse("a.sl", flag));
    Assert.Equal(new Options("a.sl", kind), Parse(flag, "a.sl"));
  }

  [Fact]
  public void FilePath_IsKeptAsGiven()
  {
    Assert.Equal("examples/fizz buzz.sl", Parse("examples/fizz buzz.sl").File);
  }

  [Fact]
  public void NoArguments_IsAnError()
  {
    Assert.Equal("no file given", Error());
  }

  [Theory]
  [InlineData("--ast")]
  [InlineData("--tokens")]
  [InlineData("--bytecode")]
  public void OnlyAFlag_IsAnError(string flag)
  {
    Assert.Equal("no file given", Error(flag));
  }

  [Theory]
  [InlineData("--ats")]
  [InlineData("--")]
  [InlineData("--AST")]
  [InlineData("--tokens=yes")]
  public void UnknownOption_IsAnError(string flag)
  {
    Assert.Equal($"unknown option '{flag}'", Error("a.sl", flag));
  }

  // The unknown option is reported even when a dump is already set.
  [Fact]
  public void UnknownOptionAfterADump_IsReportedAsUnknown()
  {
    Assert.Equal("unknown option '--foo'", Error("a.sl", "--ast", "--foo"));
  }

  [Theory]
  [InlineData("--ast", "--tokens")]
  [InlineData("--tokens", "--ast")]
  [InlineData("--ast", "--ast")]
  [InlineData("--bytecode", "--ast")]
  [InlineData("--tokens", "--bytecode")]
  public void TwoDumps_AreAnError(string first, string second)
  {
    Assert.Equal("use only one of --tokens, --ast and --bytecode", Error("a.sl", first, second));
  }

  [Fact]
  public void TwoFiles_AreAnErrorNamingBoth()
  {
    Assert.Equal("expected one file, got 'a.sl' and 'b.sl'", Error("a.sl", "b.sl"));
  }
}
