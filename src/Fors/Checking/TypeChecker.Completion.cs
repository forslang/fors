using Fors.Syntax;

namespace Fors.Checking;

// What the editor asks of the checker while completing after a pipe:
// `xs >> |` is checked with a probe name standing for the stage being
// typed, whose call records the type of the value piped into it, and the
// functions able to take that value first are listed.
internal partial class TypeChecker
{
  // No program can mean this name, so a call of it is only ever the probe.
  internal const string PipeProbe = "__fors_completion_probe";

  // The type of the value piped into the probe, once the file is checked.
  internal TypeSymbol? PipedIntoProbe { get; private set; }

  // `x >> probe(…)`: the piped value is checked (and the other arguments,
  // for what they record), the call itself means nothing.
  private bool CheckedProbe(CallExpression e)
  {
    if (e is not { Callee: NameExpression { Name: PipeProbe } })
    {
      return false;
    }

    for (var i = 0; i < e.Arguments.Count; i++)
    {
      var type = CheckExpression(e.Arguments[i]);
      if (i == 0 && e.IsPiped)
      {
        PipedIntoProbe = type;
      }
    }

    return true;
  }

  // Every function the file can reach that takes a value of the type piped
  // into the probe first: by its bare name (Module null: the prelude's, the
  // file's own, those a `use` brought in) or by its module's full path.
  // Anything says its first parameter takes any value (`print[T](value: T)`),
  // which an editor ranks below those made for the type.
  internal IReadOnlyList<(string? Module, string Name, bool Anything)> PipeTargets()
  {
    if (PipedIntoProbe is not { } probe)
    {
      return [];
    }

    var piped = Resolve(probe);
    if (IsVague(piped))
    {
      return [];
    }

    var found = new List<(string?, string, bool)>();
    foreach (var (name, variable) in Globals)
    {
      if (Takes(variable, piped) is { } anything)
      {
        found.Add((null, name, anything));
      }
    }

    foreach (var (path, variable) in _moduleNatives)
    {
      var dot = path.LastIndexOf('.');
      if (dot > 0 && Takes(variable, piped) is { } anything)
      {
        found.Add((path[..dot], path[(dot + 1)..], anything));
      }
    }

    return found;
  }

  // A value nothing is known about fits every function, so nothing is
  // worth narrowing the list to.
  private static bool IsVague(TypeSymbol type) =>
    type is PrimitiveTypeSymbol { Name: "unknown" or "never" } || type == TypeSymbol.Unknown;

  // Whether the function takes the value first: null if not, otherwise
  // whether it takes any value there.
  private bool? Takes(Variable variable, TypeSymbol piped)
  {
    if (variable.TraitFunction is { } trait)
    {
      return FindImpl(trait.Trait, piped) is not null
        && trait.Trait.Declaration.Functions[trait.Index].Parameters is [{ Type: NamedType { Name: "Self" } }, ..]
          ? false
          : null;
    }

    IReadOnlyList<FunctionTypeSymbol> shapes = variable.Shapes
      ?? ((variable.Signature ?? variable.Type) is FunctionTypeSymbol single ? [single] : []);
    bool? takes = null;
    for (var i = 0; i < shapes.Count; i++)
    {
      if (shapes[i].Parameters is not [var first, ..])
      {
        continue;
      }

      var bindings = new Dictionary<string, TypeSymbol>();
      Unify(first, piped, bindings);
      if (!TypeSymbol.IsAssignable(TypeSymbol.Substitute(first, bindings), piped))
      {
        continue;
      }

      // `abs[T: Number]` takes only numbers, `sort[T: Ordered]` only lists
      // of what can be ordered.
      var typeParameters = variable.Declarations is { } declarations && i < declarations.Count
        ? declarations[i].TypeParameters
        : variable.Function?.TypeParameters ?? [];
      var constrained = typeParameters.Where(t => t.Constraints.Count > 0).ToList();
      if (constrained.Any(t => bindings.TryGetValue(t.Name, out var bound) && !Satisfies(bound, t.Constraints)))
      {
        continue;
      }

      // a bare `T`, or a `T?` taking a value that is never none
      // (`expect`), is made for no type in particular
      var anything = first is TypeParameterSymbol
        || first is OptionalTypeSymbol { Inner: TypeParameterSymbol } && piped is not OptionalTypeSymbol
        || IsVague(first);
      takes = takes is false ? false : anything;
    }

    return takes;
  }

  // The full path a module's alias stands for in this file.
  internal string ModulePathOf(string alias) => _moduleAliases.GetValueOrDefault(alias, alias);

  private bool Satisfies(TypeSymbol type, IReadOnlyList<NamedType> constraints) =>
    IsVague(type) || constraints.All(c => c.Name switch
    {
      "Ordered" => IsOrdered(type),
      "Number" => type == TypeSymbol.Int || type == TypeSymbol.Float,
      _ => LookupTrait(c) is not { } trait || FindImpl(trait, type) is not null,
    });

  // Each match whose value's type is known: where its arms' bodies are, and
  // the patterns its arms don't cover yet, for completion inside it.
  internal sealed record CheckedMatch(Span Span, IReadOnlyList<Span> Bodies, IReadOnlyList<string> Missing);

  private readonly List<CheckedMatch> _matches = [];

  internal IReadOnlyList<CheckedMatch> MatchSites => _matches;

  // An arm for each pattern a match misses, with a todo body, and a `_` arm
  // for the rest. The checker has no text, so the arms are indented from
  // the match's spans: under the first arm, or two spaces in from where
  // the match's statement starts.
  private static IReadOnlyList<DiagnosticFix> MissingArmFixes(MatchExpression e, IReadOnlyList<string> missing)
  {
    var fixes = new List<DiagnosticFix>();
    if (missing.Count > 0)
    {
      var title = missing.Count == 1 ? $"Add an arm for {missing[0]}" : "Add the missing arms";
      fixes.Add(new DiagnosticFix(title, [Arms(e, missing)]));
    }

    fixes.Add(new DiagnosticFix("Add a '_' arm for the rest", [Arms(e, ["_"])]));
    return fixes;
  }

  private static TextChange Arms(MatchExpression e, IReadOnlyList<string> patterns)
  {
    static string Arm(string pattern) => $"{pattern} {{ \"write this arm\" >> todo }}";

    if (e.Arms.Count > 0)
    {
      var first = e.Arms[0].Span.Start;
      var last = e.Arms[^1].Span.End;
      var at = Span.Empty(last);
      return first.Line == e.KeywordSpan.Start.Line
        ? new TextChange(at, string.Concat(patterns.Select(p => $" {Arm(p)}")))
        : new TextChange(at, string.Concat(patterns.Select(p => $"\n{new string(' ', first.Column - 1)}{Arm(p)}")));
    }

    // `match {}`: the arms go before the closing brace, on lines of their
    // own; when the brace has a line of its own, at that line's start
    var indent = new string(' ', Math.Max(0, e.Span.Start.Column - 1));
    var close = e.Span.End;
    var brace = close with { Index = close.Index - 1, Column = close.Column - 1 };
    if (brace.Line != e.KeywordSpan.Start.Line)
    {
      var lineStart = brace with { Index = brace.Index - (brace.Column - 1), Column = 1 };
      return new TextChange(Span.Empty(lineStart), string.Concat(patterns.Select(p => $"{indent}  {Arm(p)}\n")));
    }

    return new TextChange(Span.Empty(brace),
      string.Concat(patterns.Select(p => $"\n{indent}  {Arm(p)}")) + $"\n{indent}");
  }

  // `Point(x: 1)` missing y: `, y: "y" >> todo` after the last argument, or
  // inside the parentheses when there is none.
  private static DiagnosticFix MissingNamesFix(CallExpression e, IReadOnlyList<string> names, string title)
  {
    var values = string.Join(", ", names.Select(n => $"{n}: \"{n}\" >> todo"));
    if (e.Arguments.Count > 0)
    {
      return new DiagnosticFix(title, [new TextChange(Span.Empty(e.Arguments[^1].Span.End), $", {values}")]);
    }

    var close = e.Span.End;
    return new DiagnosticFix(title,
      [new TextChange(Span.Empty(close with { Index = close.Index - 1, Column = close.Column - 1 }), values)]);
  }

  // An impl missing some of its trait's functions: each written for the
  // impl's type, with a todo body.
  private static DiagnosticFix MissingFunctionsFix(ImplDeclaration impl, IReadOnlyList<TraitFunction> missing)
  {
    var type = Printer.Print(impl.Type);
    string Written(TypeNode node) => ForSelf(Printer.Print(node), type);
    var functions = missing.Select(f =>
      $"fn {f.Name}({string.Join(", ", f.Parameters.Select(p => $"{p.Name}: {Written(p.Type)}"))})"
      + (f.ReturnType is { } returned ? $": {Written(returned)}" : "")
      + $" {{ \"{f.Name}\" >> todo }}").ToList();
    return new DiagnosticFix(missing.Count == 1 ? $"Add '{missing[0].Name}'" : "Add the missing functions",
      [FunctionsInto(impl, functions)]);
  }

  // `Self` in a written type, as a word, replaced by the impl's type.
  private static string ForSelf(string written, string type) =>
    System.Text.RegularExpressions.Regex.Replace(written, @"\bSelf\b", type);

  // Functions put into an impl: after its last function, at its column, or
  // into its empty body, two spaces in.
  private static TextChange FunctionsInto(ImplDeclaration impl, IReadOnlyList<string> functions)
  {
    if (impl.Functions.Count > 0)
    {
      var column = impl.Functions[0].Span.Start.Column;
      return new TextChange(Span.Empty(impl.Functions[^1].Span.End),
        string.Concat(functions.Select(f => $"\n{new string(' ', column - 1)}{f}")));
    }

    var indent = new string(' ', Math.Max(0, impl.Span.Start.Column - 1));
    var close = impl.Span.End;
    var brace = close with { Index = close.Index - 1, Column = close.Column - 1 };
    if (brace.Line != impl.Span.Start.Line)
    {
      var lineStart = brace with { Index = brace.Index - (brace.Column - 1), Column = 1 };
      return new TextChange(Span.Empty(lineStart), string.Concat(functions.Select(f => $"{indent}  {f}\n")));
    }

    return new TextChange(Span.Empty(brace), string.Concat(functions.Select(f => $"\n{indent}  {f}")) + $"\n{indent}");
  }

  // The function whose type parameters' traits are in force, to add one to.
  private FunctionDeclaration? _constrainedFunction;

  // `[T]` that should be `[T: Show]`: the trait added to the type parameter
  // where the function declares it (null for the standard library's
  // Ordered, by name).
  private IReadOnlyList<DiagnosticFix>? RequireFixes(string parameter, TraitDefinition? trait)
  {
    var name = trait?.Name ?? "Ordered";
    if (_constrainedFunction?.TypeParameters.FirstOrDefault(t => t.Name == parameter && t.Span.Start.Line > 0)
        is not { } declared)
    {
      return null;
    }

    var change = declared.Constraints.Count == 0
      ? new TextChange(Span.Empty(declared.Span.End), $": {name}")
      : new TextChange(Span.Empty(declared.Constraints[^1].Span.End), $" + {name}");
    return [new DiagnosticFix($"Require {name} of '{parameter}'", [change])];
  }

  // A struct or enum of this file without type parameters that lacks the
  // trait: derive it when every function has a default body, or write an
  // impl for it after its declaration, with todo bodies.
  private IReadOnlyList<DiagnosticFix>? TraitFixes(TypeSymbol type, TraitDefinition trait)
  {
    if (OwnDeclaration(type) is not var (name, nameSpan, derives, declarationEnd))
    {
      return null;
    }

    var fixes = new List<DiagnosticFix>();
    if (trait.Declaration.Functions.All(f => f.Default is not null))
    {
      fixes.Add(DeriveFix(trait.Name, nameSpan, derives));
    }

    var missing = trait.Declaration.Functions.Where(f => f.Default is null).Select(f =>
      $"  fn {f.Name}({string.Join(", ", f.Parameters.Select(p => $"{p.Name}: {ForSelf(Printer.Print(p.Type), name)}"))})"
      + (f.ReturnType is { } returned ? $": {ForSelf(Printer.Print(returned), name)}" : "")
      + $" {{ \"{f.Name}\" >> todo }}");
    fixes.Add(new DiagnosticFix($"Write impl {trait.Name} for {name}",
      [new TextChange(Span.Empty(declarationEnd), $"\n\nimpl {trait.Name} for {name} {{\n{string.Join("\n", missing)}\n}}")]));
    return fixes;
  }

  // `P isn't ordered`: derive Ordered, or write the order by hand.
  private IReadOnlyList<DiagnosticFix>? OrderedFixes(TypeSymbol type)
  {
    if (OwnDeclaration(type) is not var (name, nameSpan, derives, declarationEnd))
    {
      return null;
    }

    return
    [
      DeriveFix("Ordered", nameSpan, derives),
      new DiagnosticFix($"Write impl Ordered for {name}", [new TextChange(Span.Empty(declarationEnd),
        $"\n\nimpl Ordered for {name} {{\n  fn compare(a: {name}, b: {name}): int {{ \"compare\" >> todo }}\n}}")]),
    ];
  }

  private static DiagnosticFix DeriveFix(string trait, Span nameSpan, IReadOnlyList<NamedType> derives) =>
    new($"Derive {trait}", [derives.Count == 0
      ? new TextChange(Span.Empty(nameSpan.End), $": {trait}")
      : new TextChange(Span.Empty(derives[^1].Span.End), $" + {trait}")]);

  // The struct or enum the type is, when this file declares it without
  // type parameters: its name, where it is, what it derives, and where its
  // declaration ends.
  private (string Name, Span NameSpan, IReadOnlyList<NamedType> Derives, Position End)? OwnDeclaration(TypeSymbol type) =>
    type switch
    {
      StructTypeSymbol { Definition.Declaration: var d } when _program.Structs.Contains(d) && d.TypeParameters.Count == 0
        => (d.Name, d.NameSpan, d.Derives, d.Span.End),
      EnumTypeSymbol { Definition.Declaration: var d } when _program.Enums.Contains(d) && d.TypeParameters.Count == 0
        => (d.Name, d.NameSpan, d.Derives, d.Span.End),
      _ => null,
    };

  // A value of one type where another is wanted, when a conversion gives
  // it: `string(…)` around a number or bool, `float(…)` and `int(…)`
  // between numbers and from text; an optional where its value is wanted
  // gets a fallback (`?? 0`) or `expect`.
  private static IReadOnlyList<DiagnosticFix>? ConversionFixes(TypeSymbol expected, TypeSymbol actual, Span span)
  {
    if (span.Start.Index == span.End.Index)
    {
      return null;
    }

    DiagnosticFix Around(string title, string before, string after) =>
      new(title, [new TextChange(Span.Empty(span.Start), before), new TextChange(Span.Empty(span.End), after)]);

    var fixes = new List<DiagnosticFix>();
    var from = actual == TypeSymbol.Int ? "int" : actual == TypeSymbol.Float ? "float" : actual == TypeSymbol.String ? "string"
      : actual == TypeSymbol.Bool ? "bool" : null;
    if (expected == TypeSymbol.String && from is "int" or "float" or "bool")
    {
      fixes.Add(Around("Turn it into text with string(…)", "string(", ")"));
    }
    else if (expected == TypeSymbol.Float && from is "int" or "string")
    {
      fixes.Add(Around("Turn it into a float with float(…)", "float(", ")"));
    }
    else if (expected == TypeSymbol.Int && from is "float")
    {
      fixes.Add(Around("Turn it into an int with int(…), dropping the fraction", "int(", ")"));
    }
    else if (expected == TypeSymbol.Int && from is "string")
    {
      fixes.Add(Around("Read it as an int with int(…)", "int(", ")"));
    }
    else if (actual is OptionalTypeSymbol { Inner: var inner } && TypeSymbol.IsAssignable(expected, inner))
    {
      var fallback = inner == TypeSymbol.Int ? "0" : inner == TypeSymbol.Float ? "0.0" : inner == TypeSymbol.String ? "\"\""
        : inner == TypeSymbol.Bool ? "false" : inner is ListTypeSymbol ? "[]" : inner is MapTypeSymbol ? "[:]" : null;
      if (fallback is not null)
      {
        fixes.Add(new DiagnosticFix($"Fall back to {fallback} when it is none",
          [new TextChange(Span.Empty(span.End), $" ?? {fallback}")]));
      }

      fixes.Add(Around("Stop the program when it is none, with expect(…)", "expect(", ", \"a value\")"));
    }

    return fixes;
  }
}
