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

  // A function per case that holds values, made the first time the case is
  // used as a value (`xs >> lists.map(Ok)`), shared by every compiler.
  private Dictionary<EnumCaseShape, FunctionObject> _caseFunctions = new(ReferenceEqualityComparer.Instance);

  // Each `?>>` and `??` over a Result, as the type checker found them; for a
  // `?>>`, whether the stage's value is wrapped in Ok.
  internal IReadOnlyDictionary<Expression, bool> ResultOperators { get; init; } =
    new Dictionary<Expression, bool>();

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
          new CompiledCase(ShapeOf(declaration, enumCase, i), enumCase));
      }
    }

    return cases;
  }

  private static EnumCaseShape ShapeOf(EnumDeclaration declaration, EnumCase enumCase, int index) =>
    new(declaration.Name, enumCase.Name, index, enumCase.Types.Count,
      enumCase.ValueNames?.Select(n => n.Text).ToArray());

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
          var shape = ShapeOf(declaration, enumCase, i);
          _cases.TryAdd(enumCase.Name, new CompiledCase(shape, enumCase));
        }
      }
    }
    // the cases code made while compiling names by a hidden name
    foreach (var (name, target) in Checking.HiddenTypeNames.All())
    {
      if (target is Checking.EnumCaseInfo info)
      {
        _cases.TryAdd(name, new CompiledCase(ShapeOf(info.Enum.Declaration, info.Declaration, info.Index), info.Declaration));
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
    if (NamedOrder(e, created) is { } order)
    {
      // The values run in the order written and are kept in a hidden
      // tuple, then taken out in the case's order.
      for (var i = 0; i < e.Arguments.Count; i++)
      {
        CompileExpression(((NamedArgumentExpression)e.Arguments[i]).Value);
        if (i == 0 && traced)
        {
          TraceHead(e.Arguments[i]);
        }
      }

      Emit(OpCode.MakeTuple, e.Span, e.Arguments.Count);
      var tuple = _stackHeight - 1;
      EmitConstant(Value.EnumCase(created.Shape), e.Span);
      foreach (var written in order)
      {
        Emit(OpCode.GetLocal, e.Span, tuple);
        Emit(OpCode.GetTupleItem, e.Span, written);
      }

      Emit(OpCode.MakeVariant, e.Span, e.Arguments.Count);
      Emit(OpCode.PopUnder, e.Span, 1);
      if (traced)
      {
        TraceStage(">>", e);
      }

      return;
    }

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

  // For a case whose values have names, created with them in another order
  // than declared: for each value in the case's order, which argument gives
  // it. Null when they come in the case's order, or when the creation is
  // wrong (which the type checker reports, and nothing runs).
  private static int[]? NamedOrder(CallExpression e, CompiledCase created)
  {
    if (created.Declaration.ValueNames is not { } names || e.Arguments.Count != names.Count)
    {
      return null;
    }

    var order = new int[names.Count];
    for (var j = 0; j < names.Count; j++)
    {
      var written = e.Arguments.ToList().FindIndex(a => a is NamedArgumentExpression n && n.Name == names[j].Text);
      if (written < 0)
      {
        return null;
      }

      order[j] = written;
    }

    return order.Distinct().Count() == order.Length && order.Where((w, j) => w != j).Any() ? order : null;
  }

  // A case named on its own: `Red` is a value, and a case holding values a
  // function that makes one: its parameters, in slots 1 to n, become the
  // values.
  private void CompileCaseName(CompiledCase compiled, string name, Span span)
  {
    var shape = compiled.Shape;
    if (shape.Arity == 0)
    {
      EmitConstant(Value.EnumCase(shape), span);
      Emit(OpCode.MakeVariant, span, 0);
      return;
    }

    if (!_caseFunctions.TryGetValue(shape, out var function))
    {
      var chunk = new Chunk();
      function = new FunctionObject(name, shape.Arity, chunk);
      chunk.Add(OpCode.Constant, Span.Hidden, chunk.AddConstant(Value.EnumCase(shape)));
      for (var slot = 1; slot <= shape.Arity; slot++)
      {
        chunk.Add(OpCode.GetLocal, Span.Hidden, slot);
      }

      chunk.Add(OpCode.MakeVariant, Span.Hidden, shape.Arity);
      chunk.Add(OpCode.Return, Span.Hidden);
      _caseFunctions[shape] = function;
    }

    EmitConstant(Value.Function(function), span);
  }

  // `x?` on a Result: an Err is returned from the function as it is, an Ok
  // replaced by its value. On anything else (an optional, as the checker
  // found): none is returned, any other value kept. Return drops the whole
  // frame, as for `return`.
  private void CompileTry(TryExpression e)
  {
    if (_program is not null)
    {
      _diagnostics.Report("'?' must be inside a function", e.Span,
        hint: "it returns a failure from the function it is in");
      CompileExpression(e.Operand);
      return;
    }

    CompileExpression(e.Operand);
    if (ResultOperators.ContainsKey(e))
    {
      var slot = _stackHeight - 1;
      Emit(OpCode.GetLocal, e.Span, slot);
      Emit(OpCode.IsCase, e.Span, _chunk.AddConstant(Value.EnumCase(Results.ErrShape)));
      var toOk = Emit(OpCode.JumpIfFalse, e.Span);
      Emit(OpCode.GetLocal, e.Span, slot);
      Emit(OpCode.Return, e.Span);
      _chunk.Patch(toOk, _chunk.Count);
      Emit(OpCode.GetCaseValue, e.Span, 0);
      return;
    }

    // JumpIfNotNone keeps the value when it jumps; on none it pops it.
    var toValue = Emit(OpCode.JumpIfNotNone, e.Span);
    EmitConstant(Value.None, e.Span);
    Emit(OpCode.Return, e.Span);
    _chunk.Patch(toValue, _chunk.Count);
    _stackHeight++;
  }

  // `result ?? fallback`: an Ok is replaced by its value; an Err is dropped
  // and the fallback runs instead, only then.
  private void CompileResultFallback(BinaryExpression e)
  {
    var traced = IsTraced(e);
    CompileExpression(e.Left);
    if (traced)
    {
      TraceHead(e.Left);
    }

    Emit(OpCode.GetLocal, e.Span, _stackHeight - 1);
    Emit(OpCode.IsCase, e.Span, _chunk.AddConstant(Value.EnumCase(Results.OkShape)));
    var toFallback = Emit(OpCode.JumpIfFalse, e.Span);
    Emit(OpCode.GetCaseValue, e.Span, 0);
    var toEnd = Emit(OpCode.Jump, e.Span);
    _chunk.Patch(toFallback, _chunk.Count);
    Emit(OpCode.Pop, e.Span);
    CompileExpression(e.Right);
    _chunk.Patch(toEnd, _chunk.Count);
    if (traced)
    {
      TraceStage("??", e.Right);
    }
  }

  // `value ?>> stage` on a Result: an Err is the result as it is; otherwise
  // the Ok's value becomes the stage's input, a hidden local as for `?>>` on
  // an optional, and the stage's value is wrapped in Ok unless it is a
  // Result itself.
  private void CompileResultPipe(OptionalPipeExpression e, bool wrap)
  {
    var traced = IsTraced(e);
    CompileExpression(e.Value);
    if (traced)
    {
      TraceHead(e.Value);
      _untracedStages.Add(e.Stage);
    }

    var slot = _stackHeight - 1;
    Emit(OpCode.GetLocal, e.Span, slot);
    Emit(OpCode.IsCase, e.Span, _chunk.AddConstant(Value.EnumCase(Results.ErrShape)));
    Emit(OpCode.Not, e.Span);
    var toEnd = Emit(OpCode.JumpIfFalse, e.Span);

    Emit(OpCode.GetLocal, e.Span, slot);
    Emit(OpCode.GetCaseValue, e.Span, 0);
    _pipedValueSlots.Push(_stackHeight - 1);
    CompileExpression(e.Stage);
    _pipedValueSlots.Pop();
    if (wrap)
    {
      var result = _stackHeight - 1;
      EmitConstant(Value.EnumCase(Results.OkShape), e.Span);
      Emit(OpCode.GetLocal, e.Span, result);
      Emit(OpCode.MakeVariant, e.Span, 1);
      Emit(OpCode.PopUnder, e.Span, 1);
    }

    Emit(OpCode.PopUnder, e.Span, 2);
    _chunk.Patch(toEnd, _chunk.Count);
    if (traced)
    {
      TraceStage("?>>", e.Stage);
    }
  }

  // The value is a hidden local the arms test. Each arm's tests jump to the
  // next arm when they fail; then its names are bound to the values they
  // stand for, as locals, its body runs, they are dropped and it jumps to
  // the end. Without an arm that fits anything, the end of the arms stops
  // the program with NoMatch. When the first arms (MinSwitchArms or more)
  // each test only a literal or a case, a MatchSwitch jumps straight to the
  // body of the one that fits, and those arms emit no tests; a value none of
  // them fits goes on to the other arms, tested in turn.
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

    var keys = new List<Value>();
    foreach (var arm in e.Arms)
    {
      if (!TrySwitchKey(arm.Pattern, out var key))
      {
        break;
      }

      keys.Add(key);
    }

    var switched = keys.Count >= MinSwitchArms ? keys.Count : 0;
    var armStarts = new List<int>();
    var rest = -1;
    if (switched > 0)
    {
      // The pairs are data: added straight to the chunk, without Emit's
      // stack bookkeeping, since they never run.
      Emit(OpCode.MatchSwitch, e.KeywordSpan, switched);
      for (var i = 0; i < switched; i++)
      {
        var span = e.Arms[i].Pattern.Span;
        _chunk.Add(OpCode.Constant, span, _chunk.AddConstant(keys[i]));
        armStarts.Add(_chunk.Add(OpCode.Jump, span));
      }

      rest = Emit(OpCode.Jump, e.KeywordSpan);
    }

    for (var a = 0; a < e.Arms.Count; a++)
    {
      var arm = e.Arms[a];
      var fails = new List<int>();
      if (a < switched)
      {
        _chunk.Patch(armStarts[a], _chunk.Count);
      }
      else
      {
        if (a == switched && rest >= 0)
        {
          _chunk.Patch(rest, _chunk.Count);
        }

        CompileTest(arm.Pattern, subject, [], fails);
        fitsAnything |= fails.Count == 0;
      }

      var bindings = new List<(string Name, Span Span, Step[]? Path)>();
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
        _locals.Add(new Local(name, _stackHeight - 1, false, _blockDepth, span, "bound by the pattern"));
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
    }

    // every arm in the table: a value none of them fits ends here
    if (switched == e.Arms.Count && rest >= 0)
    {
      _chunk.Patch(rest, _chunk.Count);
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

  // Below this many arms, testing them in turn costs no more than the table.
  private const int MinSwitchArms = 3;

  // The key a MatchSwitch finds an arm by: the literal a literal pattern
  // tests, or the case of a case pattern whose values are only names or `_`,
  // which test nothing.
  private bool TrySwitchKey(Pattern pattern, out Value key)
  {
    switch (pattern)
    {
      case LiteralPattern p when TryGetLiteral(p.Value, out var literal):
        key = literal;
        return true;
      case CasePattern p when _cases.TryGetValue(p.Name, out var compiled)
                              && (CasePatterns.ByPosition(p, compiled.Declaration) ?? p.Arguments ?? [])
                              .All(TestsNothing):
        key = Value.EnumCase(compiled.Shape);
        return true;
      default:
        key = default;
        return false;
    }
  }

  private static bool TestsNothing(Pattern pattern) => pattern switch
  {
    WildcardPattern or BindingPattern => true,
    NamedPattern p => TestsNothing(p.Pattern),
    _ => false,
  };

  // A step into a matched value: a case's value, a tuple's item, a list's
  // item (counted from the end when negative, -1 the last), or a list's
  // items between the first Index and the last Back, as a list.
  private enum StepKind { CaseValue, TupleItem, ListItem, ListRest }

  private readonly record struct Step(StepKind Kind, int Index, int Back = 0);

  private static Step TupleStep(int i) => new(StepKind.TupleItem, i);

  // Pushes the matched value, or the value at `path` inside it.
  private void EmitAccess(int subject, Step[] path, Span span)
  {
    Emit(OpCode.GetLocal, span, subject);
    foreach (var step in path)
    {
      switch (step.Kind)
      {
        case StepKind.CaseValue:
          Emit(OpCode.GetCaseValue, span, step.Index);
          break;
        case StepKind.TupleItem:
          Emit(OpCode.GetTupleItem, span, step.Index);
          break;
        case StepKind.ListItem:
          Emit(OpCode.ListItem, span, step.Index);
          break;
        case StepKind.ListRest:
          EmitConstant(Value.Int(step.Back), span);
          Emit(OpCode.ListRest, span, step.Index);
          break;
      }
    }
  }

  // Leaves the stack as it found it; each check that fails jumps away.
  private void CompileTest(Pattern pattern, int subject, Step[] path, List<int> fails)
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
        var arguments = CasePatterns.ByPosition(p, compiled.Declaration) ?? p.Arguments ?? [];
        for (var i = 0; i < Math.Min(arguments.Count, compiled.Shape.Arity); i++)
        {
          CompileTest(arguments[i], subject, [.. path, new Step(StepKind.CaseValue, i)], fails);
        }

        break;
      }
      case TuplePattern p:
        // A tuple pattern fits any tuple of its size, but the value may be an
        // optional tuple, and none has no items to read.
        EmitAccess(subject, path, p.Span);
        EmitConstant(Value.None, p.Span);
        Emit(OpCode.NotEqual, p.Span);
        fails.Add(Emit(OpCode.JumpIfFalse, p.Span));
        for (var i = 0; i < p.Elements.Count; i++)
        {
          CompileTest(p.Elements[i], subject, [.. path, TupleStep(i)], fails);
        }

        break;
      case ListPattern p:
      {
        // none, for an optional list, has no items; then the length: exactly
        // the patterns' count, or at least it with a `..`.
        EmitAccess(subject, path, p.Span);
        EmitConstant(Value.None, p.Span);
        Emit(OpCode.NotEqual, p.Span);
        fails.Add(Emit(OpCode.JumpIfFalse, p.Span));
        EmitAccess(subject, path, p.Span);
        Emit(OpCode.Length, p.Span);
        EmitConstant(Value.Int(p.Prefix.Count + p.Suffix.Count), p.Span);
        Emit(p.Rest is null ? OpCode.Equal : OpCode.GreaterEqual, p.Span);
        fails.Add(Emit(OpCode.JumpIfFalse, p.Span));
        foreach (var (item, step) in ListSteps(p))
        {
          CompileTest(item, subject, [.. path, step], fails);
        }

        break;
      }
      case NamedPattern p:
        // In a case taking its values by position, which the checker reports.
        CompileTest(p.Pattern, subject, path, fails);
        break;
    }
  }

  // The names a pattern binds, in the order written, with where each value
  // is: null for a name in a pattern the type checker rejected (an unknown
  // case, or more values than the case holds), bound to none so the arm's
  // body adds no errors of its own.
  private void CollectBindings(Pattern pattern, Step[]? path, List<(string Name, Span Span, Step[]? Path)> bindings)
  {
    switch (pattern)
    {
      case BindingPattern p:
        bindings.Add((p.Name, p.Span, path));
        break;
      case CasePattern p when _cases.TryGetValue(p.Name, out var named)
                              && named.Declaration.ValueNames is { } valueNames:
      {
        // By name: each value's place in the case, null for a name it
        // doesn't have or one matched twice.
        var taken = new HashSet<string>();
        foreach (var argument in p.Arguments ?? [])
        {
          var (name, inner) = argument switch
          {
            NamedPattern n => (n.Name, n.Pattern),
            BindingPattern b => (b.Name, (Pattern)b),
            _ => ((string?)null, argument),
          };
          var place = name is null ? -1 : valueNames.ToList().FindIndex(n => n.Text == name);
          var valid = path is not null && place >= 0 && taken.Add(name!);
          CollectBindings(inner, valid ? [.. path!, new Step(StepKind.CaseValue, place)] : null, bindings);
        }

        break;
      }
      case CasePattern p:
      {
        var arity = _cases.TryGetValue(p.Name, out var compiled) ? compiled.Shape.Arity : 0;
        var arguments = p.Arguments ?? [];
        for (var i = 0; i < arguments.Count; i++)
        {
          CollectBindings(arguments[i], path is not null && i < arity ? [.. path, new Step(StepKind.CaseValue, i)] : null, bindings);
        }

        break;
      }
      case NamedPattern p:
        CollectBindings(p.Pattern, path, bindings);
        break;
      case TuplePattern p:
        for (var i = 0; i < p.Elements.Count; i++)
        {
          CollectBindings(p.Elements[i], path is null ? null : [.. path, TupleStep(i)], bindings);
        }

        break;
      case ListPattern p:
        // in the order written: the items before the `..`, its name, the
        // items after
        foreach (var (item, step) in ListSteps(p).Take(p.Prefix.Count))
        {
          CollectBindings(item, path is null ? null : [.. path, step], bindings);
        }

        if (p.Rest is { Name: { } restName } rest)
        {
          bindings.Add((restName, rest.NameSpan,
            path is null ? null : [.. path, new Step(StepKind.ListRest, p.Prefix.Count, p.Suffix.Count)]));
        }

        foreach (var (item, step) in ListSteps(p).Skip(p.Prefix.Count))
        {
          CollectBindings(item, path is null ? null : [.. path, step], bindings);
        }

        break;
    }
  }

  // Each item pattern of a list pattern with its step: the items before a
  // `..` from the start, those after it from the end.
  private static IEnumerable<(Pattern Item, Step Step)> ListSteps(ListPattern p) =>
  [
    .. p.Prefix.Select((item, i) => (item, new Step(StepKind.ListItem, i))),
    .. p.Suffix.Select((item, i) => (item, new Step(StepKind.ListItem, i - p.Suffix.Count))),
  ];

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
