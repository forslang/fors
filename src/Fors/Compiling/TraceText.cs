using Fors.Runtime;
using Fors.Syntax;

namespace Fors.Compiling;

// What `fors run --trace` writes for each place it traces, on either
// backend: a pipe stage (a piped call, `for`, `then`, `match`, a `?>>`, `_`
// or fan-out stage, and `??`) with its operator and its text as written,
// and the value a chain starts from with its text, cut to MaxLabelLength.
// The source is the text of the file the expression is in.
internal static class TraceText
{
  // The longest label kept; a longer one is cut with '…'.
  public const int MaxLabelLength = 40;

  public static (Span Span, string Label) Head(Expression head, string source) =>
    (head.Span, Label(source, head.Span.Start, head.Span.End, ""));

  public static (Span Span, string Label) Stage(string op, Expression stage, string source)
  {
    var span = new Span(StageStart(stage, source), StageEnd(stage));
    return (span, Label(source, span.Start, span.End, op + " "));
  }

  private static string Label(string source, Position start, Position end, string prefix) =>
    TraceLayout.Cut(prefix + Squash(source[start.Index..end.Index]), MaxLabelLength);

  // Where a stage starts after its operator: the callee, or the keyword of
  // `for` and `then`, which the tree doesn't keep, found before the name.
  private static Position StageStart(Expression stage, string source)
  {
    switch (stage)
    {
      case CallExpression e:
        return e.Callee.Span.Start;
      // its span starts at the piped value it stands in for
      case PlaceholderPipeExpression e:
        return StageStart(e.Stage, source);
      case MatchExpression e:
        return e.KeywordSpan.Start;
      case ForExpression or ThenExpression:
      {
        var name = stage is ForExpression f ? f.VariableSpan.Start : ((ThenExpression)stage).VariableSpan.Start;
        var index = name.Index;
        while (index > 0 && char.IsWhiteSpace(source[index - 1]))
        {
          index--;
        }

        while (index > 0 && char.IsAsciiLetter(source[index - 1]))
        {
          index--;
        }

        return PositionAt(source, index, name.File);
      }
      // The `(` before the first stage.
      case FanOutExpression { Stages: [var first, ..] } e:
      {
        var index = StageStart(first, source).Index;
        while (index > 0 && char.IsWhiteSpace(source[index - 1]))
        {
          index--;
        }

        return index > 0 && source[index - 1] == '(' ? PositionAt(source, index - 1, e.Span.Start.File) : e.Span.Start;
      }
      default:
        return stage.Span.Start;
    }
  }

  private static Position StageEnd(Expression stage)
  {
    return stage switch
    {
      MatchExpression e => e.KeywordSpan.End,
      ForExpression e => e.VariableSpan.End,
      ThenExpression e => e.VariableSpan.End,
      _ => stage.Span.End,
    };
  }

  // Lines end at '\n', as the lexer counts them; columns count from 1.
  private static Position PositionAt(string source, int index, string? file)
  {
    var lineStart = index == 0 ? 0 : source.LastIndexOf('\n', index - 1) + 1;
    var line = 1 + source.AsSpan(0, lineStart).Count('\n');
    return new Position(index, line, index - lineStart + 1) { File = file };
  }

  // Whether the expression is a stage, which traces itself, so that as a
  // chain's start it isn't traced again.
  public static bool IsStage(Expression expression)
  {
    expression = Unparenthesized(expression);
    if (expression is TryExpression t)
    {
      return IsStage(t.Operand);
    }

    return expression is CallExpression { IsPiped: true } or ForExpression or ThenExpression or OptionalPipeExpression
      or PlaceholderPipeExpression or PipedValueExpression or MatchExpression or FanOutExpression
      or BinaryExpression { Operator: BinaryOperator.Fallback };
  }

  private static Expression Unparenthesized(Expression expression)
  {
    while (expression is ParenthesizedExpression p)
    {
      expression = p.Inner;
    }

    return expression;
  }

  // A stage written over several lines reads as one.
  private static string Squash(string text)
  {
    return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
  }
}
