using Fors.Bytecode;
using Fors.Runtime;
using Fors.Syntax;

namespace Fors.Compiling;

// `fors run --trace`: a Trace instruction after every pipe stage (a piped
// call, `for`, `then`, a `?>>` or `_` stage, and `??`), and after the value
// a chain starts from, each labelled with its source text.
internal partial class Compiler
{
  // The longest label kept; a longer one is cut with '…'.
  private const int MaxLabelLength = 40;

  // The text of the file being compiled when tracing, which labels are cut
  // from; null when not tracing. The standard library's functions never get
  // it, so their insides aren't traced.
  internal string? TraceSource { get; init; }

  // Stages traced by the `?>>` or `_` around them, with that operator,
  // instead of by themselves.
  private readonly HashSet<Expression> _untracedStages = new(ReferenceEqualityComparer.Instance);

  private bool IsTraced(Expression stage)
  {
    return TraceSource is not null && !_untracedStages.Remove(stage);
  }

  // Traces the value a chain starts from, unless it is itself a stage,
  // which traces itself.
  private void TraceHead(Expression head)
  {
    if (IsStage(Unparenthesized(head)))
    {
      return;
    }

    EmitTrace(head.Span.Start, head.Span.End, "");
  }

  private void TraceStage(string op, Expression stage)
  {
    EmitTrace(StageStart(stage), StageEnd(stage), op + " ");
  }

  private void EmitTrace(Position start, Position end, string prefix)
  {
    var label = TraceLayout.Cut(prefix + Squash(TraceSource![start.Index..end.Index]), MaxLabelLength);
    Emit(OpCode.Trace, new Span(start, end), _chunk.AddConstant(Value.String(label)));
  }

  // Where a stage starts after its operator: the callee, or the keyword of
  // `for` and `then`, which the tree doesn't keep, found before the name.
  private Position StageStart(Expression stage)
  {
    switch (stage)
    {
      case CallExpression e:
        return e.Callee.Span.Start;
      // its span starts at the piped value it stands in for
      case PlaceholderPipeExpression e:
        return StageStart(e.Stage);
      case MatchExpression e:
        return e.KeywordSpan.Start;
      case ForExpression or ThenExpression:
      {
        var name = stage is ForExpression f ? f.VariableSpan.Start : ((ThenExpression)stage).VariableSpan.Start;
        var index = name.Index;
        while (index > 0 && char.IsWhiteSpace(TraceSource![index - 1]))
        {
          index--;
        }

        while (index > 0 && char.IsAsciiLetter(TraceSource![index - 1]))
        {
          index--;
        }

        return PositionAt(index, name.File);
      }
      // The `(` before the first stage.
      case FanOutExpression { Stages: [var first, ..] } e:
      {
        var index = StageStart(first).Index;
        while (index > 0 && char.IsWhiteSpace(TraceSource![index - 1]))
        {
          index--;
        }

        return index > 0 && TraceSource![index - 1] == '(' ? PositionAt(index - 1, e.Span.Start.File) : e.Span.Start;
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
  private Position PositionAt(int index, string? file)
  {
    var lineStart = index == 0 ? 0 : TraceSource!.LastIndexOf('\n', index - 1) + 1;
    var line = 1 + TraceSource!.AsSpan(0, lineStart).Count('\n');
    return new Position(index, line, index - lineStart + 1) { File = file };
  }

  private static bool IsStage(Expression expression)
  {
    if (expression is TryExpression t)
    {
      return IsStage(Unparenthesized(t.Operand));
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
