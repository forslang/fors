using Fors.Bytecode;
using Fors.Runtime;
using Fors.Syntax;

namespace Fors.Compiling;

// `fors run --trace`: a Trace instruction after every pipe stage (a piped
// call, `for`, `then`, a `?>>` or `_` stage, and `??`), and after the value
// a chain starts from, each labelled with its source text.
internal partial class Compiler
{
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
    if (TraceText.IsStage(head))
    {
      return;
    }

    EmitTrace(TraceText.Head(head, TraceSource!));
  }

  private void TraceStage(string op, Expression stage)
  {
    EmitTrace(TraceText.Stage(op, stage, TraceSource!));
  }

  private void EmitTrace((Span Span, string Label) trace)
  {
    Emit(OpCode.Trace, trace.Span, _chunk.AddConstant(Value.String(trace.Label)));
  }
}
