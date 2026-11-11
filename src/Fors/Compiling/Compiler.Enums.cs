using Fors.Bytecode;
using Fors.Runtime;
using Fors.Syntax;

namespace Fors.Compiling;

// Enums: creating a case's value (`Circle(2)`, `Red`, `5 >> Ok`) and
// matching (`x >> match { Circle(r) { … } _ { … } }`). The type checker has
// checked the values' and patterns' types and counts, and that a match
// covers every case; the runtime still stops with NoMatch when no arm fits
// a value it couldn't type.
internal partial class Compiler
{
  // A case: its shape for the runtime, and where it is declared.
  internal sealed record CompiledCase(EnumCaseShape Shape, EnumCase Declaration);

  // Every case by the name the file uses it by (`Circle`; `shapes.Circle`
  // through a whole module), shared with the function and lambda compilers.
  private Dictionary<string, CompiledCase> _cases = [];

  // The program's enums by name, for names declared twice.
  private readonly Dictionary<string, EnumDeclaration> _enums = [];

  // The prelude's enums (Result), registered after the program's own, which
  // replace one of the same name.
  internal IReadOnlyList<EnumDeclaration> PreludeEnums { get; init; } = [];

  // The prelude's cases alone, for the standard library's own functions,
  // which nothing in the program can change.
  private Dictionary<string, CompiledCase> PreludeCases()
  {
    var cases = new Dictionary<string, CompiledCase>();
    foreach (var declaration in PreludeEnums)
    {
      for (var i = 0; i < declaration.Cases.Count; i++)
      {
        var enumCase = declaration.Cases[i];
        cases.TryAdd(enumCase.Name,
          new CompiledCase(new EnumCaseShape(declaration.Name, enumCase.Name, i, enumCase.Types.Count), enumCase));
      }
    }

    return cases;
  }

  // The type checker reports names declared twice; the first one wins here.
  private void RegisterEnums(IEnumerable<EnumDeclaration> enums)
  {
    foreach (var declaration in enums.Where(e => e.Name != "" && !_structs.ContainsKey(e.Name)))
    {
      if (!_enums.TryAdd(declaration.Name, declaration))
      {
        continue;
      }

      for (var i = 0; i < declaration.Cases.Count; i++)
      {
        var enumCase = declaration.Cases[i];
        if (enumCase.Name != "" && !_structs.ContainsKey(enumCase.Name))
        {
          var shape = new EnumCaseShape(declaration.Name, enumCase.Name, i, enumCase.Types.Count);
          _cases.TryAdd(enumCase.Name, new CompiledCase(shape, enumCase));
        }
      }
    }
  }

  // The first declaration of a case taking a name a function or global wants.
  private List<DiagnosticLabel>? CaseDefined(string name) =>
    _cases.TryGetValue(name, out var compiled) ? [new DiagnosticLabel(compiled.Declaration.NameSpan, "first defined here")] : null;

  // A call whose callee names a case that no local hides: `Circle(2)`,
  // `shapes.Circle(2)`, `5 >> Ok`.
  private CompiledCase? CaseCreatedBy(CallExpression e) =>
    e.Callee is NameExpression or FieldExpression
    && TryGetPath(e.Callee, out var path)
    && RootName(e.Callee) is { } root
    && _locals.All(l => l.Name != root.Name)
    && _enclosing?.FindLocal(root.Name) is null
      ? _cases.GetValueOrDefault(path)
      : null;

  // The case constant, then the values in order, then MakeVariant.
  private void CompileCaseCreation(CallExpression e, CompiledCase created)
  {
    var traced = e.IsPiped && IsTraced(e);
    EmitConstant(Value.EnumCase(created.Shape), e.Span);
    for (var i = 0; i < e.Arguments.Count; i++)
    {
      var argument = e.Arguments[i];
      CompileExpression(argument is NamedArgumentExpression named ? named.Value : argument);
      if (i == 0 && traced)
      {
        TraceHead(argument);
      }
    }

    Emit(OpCode.MakeVariant, e.Span, e.Arguments.Count);
    if (traced)
    {
      TraceStage(">>", e);
    }
  }

  // A case named on its own: `Red` is a value, while a case holding values
  // needs them.
  private void CompileCaseName(CompiledCase compiled, string name, Span span)
  {
    if (compiled.Shape.Arity > 0)
    {
      _diagnostics.Report($"'{name}' holds values: create one with {name}(…)", span);
      EmitConstant(Value.None, span);
      return;
    }

    EmitConstant(Value.EnumCase(compiled.Shape), span);
    Emit(OpCode.MakeVariant, span, 0);
  }

  // The value is a hidden local the arms test. Each arm's tests jump to the
  // next arm when they fail; then its names are bound to the values they
  // stand for, as locals, its body runs, they are dropped and it jumps to
  // the end. Without an arm that fits anything, the end of the arms stops
  // the program with NoMatch.
  private void CompileMatch(MatchExpression e)
  {
    var traced = IsTraced(e);
    CompileExpression(e.Value);
    if (traced)
    {
      TraceHead(e.Value);
    }

    var subject = _stackHeight - 1;
    var ends = new List<int>();
    var fitsAnything = false;
    foreach (var arm in e.Arms)
    {
      var fails = new List<int>();
      CompileTest(arm.Pattern, subject, [], fails);

      var bindings = new List<(string Name, Span Span, int[]? Path)>();
      CollectBindings(arm.Pattern, [], bindings);
      var localStart = _locals.Count;
      foreach (var (name, span, path) in bindings)
      {
        if (path is null)
        {
          EmitConstant(Value.None, span);
        }
        else
        {
          EmitAccess(subject, path, span);
        }

        ReportIfModule(name, span);
        _locals.Add(new Local(name, _stackHeight - 1, false, _blockDepth, span, "bound"));
      }

      CompileBlock(arm.Body);
      _locals.RemoveRange(localStart, _locals.Count - localStart);
      if (bindings.Count > 0)
      {
        Emit(OpCode.PopUnder, arm.Span, bindings.Count);
      }

      ends.Add(Emit(OpCode.Jump, arm.Span));

      // The next arm starts without this one's value.
      _stackHeight--;
      foreach (var fail in fails)
      {
        _chunk.Patch(fail, _chunk.Count);
      }

      fitsAnything |= fails.Count == 0;
    }

    if (fitsAnything)
    {
      _stackHeight++;
    }
    else
    {
      // NoMatch stops the program; it stands for the arm's value.
      Emit(OpCode.GetLocal, e.KeywordSpan, subject);
      Emit(OpCode.NoMatch, e.KeywordSpan);
    }

    foreach (var end in ends)
    {
      _chunk.Patch(end, _chunk.Count);
    }

    Emit(OpCode.PopUnder, e.Span, 1);
    if (traced)
    {
      TraceStage(">>", e);
    }
  }

  // Pushes the matched value, or the value at `path` inside it: each step
  // a case value's place.
  private void EmitAccess(int subject, int[] path, Span span)
  {
    Emit(OpCode.GetLocal, span, subject);
    foreach (var index in path)
    {
      Emit(OpCode.GetCaseValue, span, index);
    }
  }

  // Leaves the stack as it found it; each check that fails jumps away.
  private void CompileTest(Pattern pattern, int subject, int[] path, List<int> fails)
  {
    switch (pattern)
    {
      case WildcardPattern or BindingPattern:
        break;
      case LiteralPattern p:
        EmitAccess(subject, path, p.Span);
        CompileExpression(p.Value);
        Emit(OpCode.Equal, p.Span);
        fails.Add(Emit(OpCode.JumpIfFalse, p.Span));
        break;
      case CasePattern p:
      {
        if (!_cases.TryGetValue(p.Name, out var compiled))
        {
          ReportNotACase(p);
          break;
        }

        EmitAccess(subject, path, p.Span);
        Emit(OpCode.IsCase, p.Span, _chunk.AddConstant(Value.EnumCase(compiled.Shape)));
        fails.Add(Emit(OpCode.JumpIfFalse, p.Span));
        var arguments = p.Arguments ?? [];
        for (var i = 0; i < Math.Min(arguments.Count, compiled.Shape.Arity); i++)
        {
          CompileTest(arguments[i], subject, [.. path, i], fails);
        }

        break;
      }
    }
  }

  // The names a pattern binds, in the order written, with where each value
  // is: null for a name in a pattern the type checker rejected (an unknown
  // case, or more values than the case holds), bound to none so the arm's
  // body adds no errors of its own.
  private void CollectBindings(Pattern pattern, int[]? path, List<(string Name, Span Span, int[]? Path)> bindings)
  {
    switch (pattern)
    {
      case BindingPattern p:
        bindings.Add((p.Name, p.Span, path));
        break;
      case CasePattern p:
      {
        var arity = _cases.TryGetValue(p.Name, out var compiled) ? compiled.Shape.Arity : 0;
        var arguments = p.Arguments ?? [];
        for (var i = 0; i < arguments.Count; i++)
        {
          CollectBindings(arguments[i], path is not null && i < arity ? [.. path, i] : null, bindings);
        }

        break;
      }
    }
  }

  private void ReportNotACase(CasePattern p)
  {
    if (_structs.ContainsKey(p.Name))
    {
      _diagnostics.Report($"'{p.Name}' is a struct, not a case", p.NameSpan);
    }
    else
    {
      _diagnostics.Report($"'{p.Name}' is not a case of any enum", p.NameSpan);
    }
  }
}
