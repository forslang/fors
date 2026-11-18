using Fors.Bytecode;
using Fors.Runtime;
using Fors.Syntax;

namespace Fors.Compiling;

internal partial class Compiler
{
  // For the debugger: an expression typed while the program is paused,
  // compiled after the whole program into a function whose parameters are
  // the paused frame's locals, in order, so its names mean what they mean
  // there; anything else it names is the program's globals, as in any
  // function. Its errors go to the bag given, not the program's.
  internal FunctionObject CompileEvaluation(Expression expression, IReadOnlyList<string> locals,
    DiagnosticBag diagnostics)
  {
    var function = new FunctionObject("evaluation", locals.Count, new Chunk());
    var compiler = InnerCompiler(function.Chunk, diagnostics);
    compiler._stackHeight = 1 + locals.Count;
    for (var i = 0; i < locals.Count; i++)
    {
      compiler._locals.Add(new Local(locals[i], i + 1, false, 0));
    }

    compiler.CompileExpression(expression);
    compiler.Emit(OpCode.Return, expression.Span);
    return function;
  }
}
