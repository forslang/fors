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

  // The same tokens in the same order, except that the `use` declarations
  // (which the formatter sorts, with the names in their lists) are compared
  // as a set of sets of tokens, and the comments as a set, since a trailing
  // comment moves with its `use` line. A statement's end is compared by
  // kind alone: one made from a line break and one from the end of the file
  // mean the same.
  private static bool SameTokens(ParseResult before, ParseResult after)
  {
    var (beforeUses, beforeRest) = SplitUses(before);
    var (afterUses, afterRest) = SplitUses(after);
    return beforeRest.SequenceEqual(afterRest)
           && beforeUses.SequenceEqual(afterUses)
           && before.Comments.Select(c => c.Text.TrimEnd()).Order(StringComparer.Ordinal)
             .SequenceEqual(after.Comments.Select(c => c.Text.TrimEnd()).Order(StringComparer.Ordinal));
  }

  private static (List<string> Uses, List<(TokenKind, string)> Others) SplitUses(ParseResult parsed)
  {
    var spans = parsed.Program.Uses.Select(u => u.Span).ToList();
    var uses = spans.Select(_ => new List<string>()).ToList();
    var rest = new List<(TokenKind, string)>();
    foreach (var token in parsed.Tokens)
    {
      // A statement's end and the end of the file (an empty span right
      // after the last use) don't belong to a use.
      var use = token.Kind is TokenKind.Terminator or TokenKind.EOF
        ? -1
        : spans.FindIndex(u => u.Start.Index <= token.Span.Start.Index && token.Span.End.Index <= u.End.Index);
      if (use >= 0)
      {
        uses[use].Add(token.Text);
      }
      else
      {
        rest.Add(Compared(token));
      }
    }

    return ([.. uses.Select(u => string.Join(" ", u.Order(StringComparer.Ordinal))).Order(StringComparer.Ordinal)], rest);
  }

  private static (TokenKind, string) Compared(Token token) =>
    (token.Kind, token.Kind is TokenKind.Terminator or TokenKind.EOF ? "" : token.Text);
}
