namespace Fors.Tests;

// Reading .env files (DotEnv.Parse), which `fors run` uses.
public class DotEnvTests
{
  private static IReadOnlyDictionary<string, string> Values(string text)
  {
    var parsed = DotEnv.Parse(text);
    Assert.Empty(parsed.Diagnostics);
    return parsed.Values;
  }

  private static string Value(string line) => Assert.Single(Values(line)).Value;

  [Theory]
  [InlineData("A=1", "1")]
  [InlineData("A = 1", "1")]
  [InlineData("  A=1  ", "1")]
  [InlineData("A=", "")]
  [InlineData("A=hello world", "hello world")]
  [InlineData("A=https://example.com/a?b=c", "https://example.com/a?b=c")]
  [InlineData("A=1 # a comment", "1")]
  [InlineData("A= # only a comment", "")]
  [InlineData("A=a#b", "a#b")]
  [InlineData("A=#b", "#b")]
  [InlineData("A=${HOME}", "${HOME}")]
  [InlineData("export A=1", "1")]
  [InlineData("export\tA=1", "1")]
  [InlineData("A=\"quoted value\"", "quoted value")]
  [InlineData("A=\" spaces kept \"", " spaces kept ")]
  [InlineData("A=\"a # not a comment\" # a comment", "a # not a comment")]
  [InlineData("A=\"a\\nb\\tc\\\\d\\\"e\\rf\"", "a\nb\tc\\d\"e\rf")]
  [InlineData("A=\"\\q\"", "\\q")]
  [InlineData("A='single'", "single")]
  [InlineData("A='a\\nb \"c\" # d'", "a\\nb \"c\" # d")]
  [InlineData("A=\"\"", "")]
  [InlineData("A=it's", "it's")]
  public void ALine_GivesItsValue(string line, string value)
  {
    Assert.Equal(value, Value(line));
  }

  [Fact]
  public void CommentsAndBlankLines_AreSkipped_AndALaterLineWins()
  {
    var values = Values("# settings\n\nA=1\r\n   # indented comment\nB=2\n\t\nA=3\n");
    Assert.Equal(["A", "B"], values.Keys);
    Assert.Equal("3", values["A"]);
    Assert.Equal("2", values["B"]);
  }

  [Fact]
  public void AnEmptyFile_HasNoValues()
  {
    Assert.Empty(Values(""));
    Assert.Empty(Values("\n\n"));
  }

  [Fact]
  public void NamesKeepTheirCase_AndExportIsANameWhenAssigned()
  {
    var values = Values("lower_name=1\nexport=2\nexports=3");
    Assert.Equal(["lower_name", "export", "exports"], values.Keys);
  }

  [Theory]
  [InlineData("A", 1, 1, "expected '=' after 'A': each line is NAME=value")]
  [InlineData("A B=1", 1, 1, "expected '=' after 'A': each line is NAME=value")]
  [InlineData("=1", 1, 1, "expected a variable's name before '='")]
  [InlineData("  =1", 1, 3, "expected a variable's name before '='")]
  [InlineData("1A=x", 1, 1, "'1A' isn't a variable's name: letters, digits and '_', not starting with a digit")]
  [InlineData("A-B=x", 1, 1, "'A-B' isn't a variable's name: letters, digits and '_', not starting with a digit")]
  [InlineData("export A", 1, 8, "expected '=' after 'A': each line is NAME=value")]
  [InlineData("A=\"open", 1, 3, "this double-quoted value isn't closed on its line")]
  [InlineData("A='open", 1, 3, "this single-quoted value isn't closed on its line")]
  [InlineData("A=\"a\" b", 1, 7, "unexpected text after the closing quote (a comment starts with '#')")]
  [InlineData("A=1\n\nB", 3, 1, "expected '=' after 'B': each line is NAME=value")]
  [InlineData("A=1\r\nB C\r\n", 2, 1, "expected '=' after 'B': each line is NAME=value")]
  public void AMalformedLine_IsReportedAtItsLineAndColumn(string text, int line, int column, string message)
  {
    var diagnostic = Assert.Single(DotEnv.Parse(text).Diagnostics);
    Assert.Equal(message, diagnostic.Message);
    Assert.Equal(line, diagnostic.Span.Start.Line);
    Assert.Equal(column, diagnostic.Span.Start.Column);
    Assert.Equal(diagnostic.Span.Start.Index, text.Split('\n').Take(line - 1).Sum(l => l.Length + 1) + column - 1);
  }

  [Fact]
  public void EveryMalformedLine_IsReported_AndTheGoodOnesRead()
  {
    var parsed = DotEnv.Parse("A=1\nB\nC=3\n4=x\n");
    Assert.Equal([2, 4], parsed.Diagnostics.Select(d => d.Span.Start.Line));
    Assert.Equal(["A", "C"], parsed.Values.Keys);
  }
}
