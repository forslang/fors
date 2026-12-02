using Fors.Lexing;

namespace Fors.Tests;

// Raw strings: `r"…"` and `r"""…"""` text with no escapes or
// interpolations, for CSS, JSON, paths and patterns written as they are.
public class RawStringTests
{
  private static string Runs(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run(source, output));
    return output.ToString();
  }

  private static Token Single(string source) =>
    Assert.Single(Pipeline.Parse(source).Tokens, t => t.Kind != TokenKind.EOF && t.Kind != TokenKind.Terminator);

  [Fact]
  public void ARawString_KeepsBackslashesAndBraces()
  {
    var token = Single(@"r""C:\temp\{x}\n""");

    Assert.Equal(TokenKind.String, token.Kind);
    Assert.Equal(@"C:\temp\{x}\n", token.Value);
    Assert.Equal(@"r""C:\temp\{x}\n""", token.Text);
  }

  [Fact]
  public void RawText_IsIndentedLikeAnyText()
  {
    Assert.Equal("body { margin: 0 }\n.a { color: red }\n{\"a\": \"\\n\"}\n", Runs("""
      fn css(): string {
        r\"\"\"
          body { margin: 0 }
          .a { color: red }
          \"\"\"
      }
      css() >> print
      r\"\"\"
        {"a": "\n"}
        \"\"\" >> print
      """.Replace("\\\"", "\"")));
  }

  [Fact]
  public void AnEmptyRawString_IsEmpty()
  {
    Assert.Equal("0\n", Runs("r\"\" >> length >> print"));
  }

  [Fact]
  public void AnUnterminatedRawString_IsAnError()
  {
    Assert.Contains(Pipeline.Parse("r\"abc\n1 >> print").Diagnostics, d => d.Message == "unterminated string");
  }

  [Fact]
  public void AnRBeforeAQuote_OnlyMakesARawStringRightBeforeIt()
  {
    // a name ending in r, and r on its own, stay names
    Assert.Equal("ab\n", Runs("fn bar(s: string): string { s }\n\"ab\" >> bar >> print"));
    Assert.Equal(["r"], Pipeline.Parse("r").Tokens.Where(t => t.Kind == TokenKind.Identifier).Select(t => t.Text));
    Assert.Equal(TokenKind.Identifier, Pipeline.Parse("var\"x\"").Tokens[0].Kind);
  }

  [Fact]
  public void RawStrings_AreFormattedAsTheyAre()
  {
    const string source = "r\"a\\{b}\" -> x\nx >> print\n";

    Assert.Equal(source, Pipeline.Format(source).Text);
  }
}
