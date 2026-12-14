using Fors.Checking;
using Fors.Compiling;
using Fors.Runtime;
using Fors.Syntax;

namespace Fors.Llvm;

// `fors run --trace`, natively: after every pipe stage of the program and
// its modules (not the standard library's) and after the value a chain
// starts from, a line to stderr with the place, the stage as written and
// the value, as the VM writes it (see Compiler.Trace and TraceLayout).
// What is traced is decided as the code is emitted, by the VM compiler's
// rules, so the copies of a body the backend makes (a trait's default for
// each type, a body worked out while compiling) are traced as the VM traces
// them; the columns are as wide as the VM's, which the pipeline measures in
// the program compiled for it.
internal sealed partial class LlvmEmitter
{
  // The text of each file of the program to trace, by its path ("" for
  // the main file); null when not tracing.
  public IReadOnlyDictionary<string, string>? TraceSources { get; init; }

  // The widths of the place's and the label's columns.
  public (int Position, int Label) TraceWidths { get; init; }

  // As TraceLayout's: the most of a value a line shows.
  private const int TraceValueLength = 80;

  // What a line starts with: the place padded to its column, then that and
  // the label padded too; and the label alone, for a value reading exactly
  // like it (a literal starting a chain).
  private sealed record TraceSite(string Position, string Labelled, string Label);

  // The values chains start from, marked by the stage they start, before
  // it is emitted.
  private readonly Dictionary<Expression, TraceSite> _traceHeads = new(ReferenceEqualityComparer.Instance);

  // The stages a `?>>`, `_` or fan-out around them traces instead.
  private readonly HashSet<Expression> _untracedStages = new(ReferenceEqualityComparer.Instance);

  private bool Tracing => TraceSources is not null;

  // Before an expression is emitted: its line when it is a traced stage,
  // having marked the value its chain starts from and the stages it traces
  // itself (see the TraceHead and TraceStage calls in Compiler); else null.
  private TraceSite? EnterTrace(Expression expression)
  {
    if (!IsTracedStage(expression) || SourceOf(expression) is not { } source)
    {
      return null;
    }

    switch (expression)
    {
      case CallExpression { Arguments: [var first, ..] } e:
        MarkHead(first, source);
        return Stage(">>", e, source);
      case BinaryExpression e:
        MarkHead(e.Left, source);
        return Stage("??", e.Right, source);
      case OptionalPipeExpression e:
        MarkHead(e.Value, source);
        _untracedStages.Add(e.Stage);
        return Stage("?>>", e.Stage, source);
      case PlaceholderPipeExpression e:
        MarkHead(e.Value, source);
        return Stage(">>", e.Stage, source);
      case FanOutExpression e:
        MarkHead(e.Value, source);
        _untracedStages.UnionWith(e.Stages);
        return Stage(">>", e, source);
      case ForExpression e:
        MarkHead(ForRewrites.Of(e).Iterable, source);
        return Stage(">>", e, source);
      case ThenExpression e:
        MarkHead(e.Value, source);
        return Stage(">>", e, source);
      case MatchExpression e:
        MarkHead(e.Value, source);
        return Stage(">>", e, source);
      default:
        return null;
    }
  }

  // Whether the expression is a stage traced by itself: a call is when
  // it is piped and not a struct's creation, which the VM doesn't trace.
  // The stage inside a `_` never is, traced or not.
  private bool IsTracedStage(Expression expression)
  {
    if (!Tracing || SourceOf(expression) is null)
    {
      return false;
    }

    if (expression is PlaceholderPipeExpression placeholder)
    {
      _untracedStages.Add(placeholder.Stage);
    }

    if (_untracedStages.Contains(expression))
    {
      return false;
    }

    return expression switch
    {
      CallExpression e => e.IsPiped && e.Arguments.Count > 0 && !SpreadRewrites.TryGet(e, out _)
                          && Creation(e) is not StructTypeSymbol,
      BinaryExpression { Operator: BinaryOperator.Fallback } => true,
      OptionalPipeExpression or PlaceholderPipeExpression or FanOutExpression or ForExpression or ThenExpression
        or MatchExpression => true,
      _ => false,
    };
  }

  private string? SourceOf(Expression expression) =>
    TraceSources?.GetValueOrDefault(expression.Span.Start.File ?? "");

  private void MarkHead(Expression head, string source)
  {
    if (TraceText.IsStage(head))
    {
      return;
    }

    var (span, label) = TraceText.Head(head, source);
    // a named value (`Circle(radius: …)`) is emitted as its value
    _traceHeads[head is NamedArgumentExpression named ? named.Value : head] = Site(span, label);
  }

  private TraceSite Stage(string op, Expression stage, string source)
  {
    var (span, label) = TraceText.Stage(op, stage, source);
    return Site(span, label);
  }

  private TraceSite Site(Span span, string label)
  {
    var position = TraceLayout.PositionText(span.Start).PadRight(TraceWidths.Position) + "  ";
    return new TraceSite(position, position + label.PadRight(TraceWidths.Label) + "  ", label);
  }

  // After an expression is emitted: its line, when it is a traced stage
  // (stage, from EnterTrace) or the value a chain starts from.
  private void TraceValue(Expression expression, V value, TraceSite? stage = null)
  {
    if (!Tracing || IsDead(value))
    {
      return;
    }

    if (stage is not null)
    {
      TraceLine(stage, value);
    }
    else if (_traceHeads.TryGetValue(expression, out var head))
    {
      TraceLine(head, value);
    }
  }

  private void TraceLine(TraceSite site, V value)
  {
    // only the value's start, which is all a line shows: more than 80
    // characters' worth of bytes (four at most to a character), however
    // long the value
    var builder = Temp();
    Emit($"{builder} = call ptr @fors_builder_limited(i64 {4 * TraceValueLength})");
    Write(builder, value);
    var shown = Temp();
    Emit($"{shown} = call ptr @fors_builder_finish(ptr {builder})");
    Emit($"call void @fors_trace(ptr {Text(site.Position)}, ptr {Text(site.Labelled)}, ptr {Text(site.Label)}, "
         + $"ptr {shown})");
    Emit($"call void @fors_text_release(ptr {shown})");
  }
}
