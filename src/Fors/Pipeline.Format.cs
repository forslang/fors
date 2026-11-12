using Fors.Formatting;
using Fors.Lexing;
using Fors.Parsing;

namespace Fors;

public static partial class Pipeline
{
  // The file in Fors's one layout (see Formatter). A file that doesn't
  // parse is left alone, since a broken line could be taken for something
  // else, as gofmt does; its errors come back instead.
  public static FormatResult Format(string source)
  {
    var parsed = Parse(source);
    if (parsed.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
    {
      return new FormatResult(source, parsed.Diagnostics);
    }

    var lexed = new Lexer(source, new DiagnosticBag()).Tokenize();
    var formatted = new Formatter(source, lexed.Tokens, lexed.Comments).Format();

    // Only whitespace may change: the same tokens and comments, in the same
    // order. Anything else is a bug in the formatter, and the file stays
    // as it was.
    var after = Parse(formatted);
    if (!SameTokens(parsed, after))
    {
      var start = new Position(0, 1, 1);
      return new FormatResult(source,
      [
        new Diagnostic("the formatter would change what the program means, so the file was left as it was",
          new Span(start, start)),
      ]);
    }

    return new FormatResult(formatted, []);
  }

  // A statement's end is compared by kind alone: one made from a line break
  // and one from the end of the file mean the same.
  private static bool SameTokens(ParseResult before, ParseResult after) =>
    before.Tokens.Select(Compared).SequenceEqual(after.Tokens.Select(Compared))
    && before.Comments.Select(c => c.Text.TrimEnd()).SequenceEqual(after.Comments.Select(c => c.Text.TrimEnd()));

  private static (TokenKind, string) Compared(Token token) =>
    (token.Kind, token.Kind is TokenKind.Terminator or TokenKind.EOF ? "" : token.Text);
}
