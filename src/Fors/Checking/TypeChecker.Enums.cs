using System.Runtime.CompilerServices;
using Fors.Syntax;

namespace Fors.Checking;

// Enums: `enum Shape { Circle(int), Rect(int, int), Empty }` declares a type
// whose values are one of its cases, `Circle(2)` and `Empty` create one (a
// generic enum's type arguments come from the values, or from where the
// value goes), and `x >> match { Circle(r) { … } … }` takes one apart. A
// match's arms must have one type, and cover every value: each case of an
// enum (or a `_`), `true` and `false`, and `none` for an optional; anything
// else needs a `_` or a name, which fits every value.
internal partial class TypeChecker
{
  private TypeTable<EnumDefinition>? _enumTableField;

  // Every enum by the name the file uses it by (`Shape`, or `shapes.Shape`
  // through a whole module).
  private TypeTable<EnumDefinition> _enumTable => _enumTableField ??= new TypeTable<EnumDefinition>(StructFound);

  // The prelude's enums (Result), after the program's own, which replace
  // one of the same name, as a program's `fn` replaces a built-in.
  private readonly IReadOnlyList<EnumDeclaration> _preludeEnums = preludeEnums ?? [];

  // The prelude's enums by name, with their cases, made before anything else
  // so the natives' types can name them.
  private Dictionary<string, EnumDefinition> _preludeEnumTable = [];

  // The prelude's enums are made once and shared by every checker, since an
  // enum type is only the same with the same definition: otherwise a Result
  // a module gives and one the program expects would be two types. Keyed by
  // the prelude's list of declarations, which the standard library loads
  // once.
  private static readonly ConditionalWeakTable<IReadOnlyList<EnumDeclaration>, Dictionary<string, EnumDefinition>>
    PreludeTables = new();

  private void RegisterPreludeEnums()
  {
    _preludeEnumTable = PreludeTables.GetValue(_preludeEnums, MakePreludeTable);
  }

  private static Dictionary<string, EnumDefinition> MakePreludeTable(IReadOnlyList<EnumDeclaration> declarations)
  {
    var table = new Dictionary<string, EnumDefinition>();
    foreach (var declaration in declarations.Where(e => e.Name != ""))
    {
      table.TryAdd(declaration.Name, new EnumDefinition(declaration.Name, declaration,
        [.. declaration.TypeParameters.Select(p => p.Name)]));
    }

    foreach (var definition in table.Values)
    {
      var typeParameters = definition.TypeParameters.ToHashSet();
      for (var i = 0; i < definition.Declaration.Cases.Count; i++)
      {
        var enumCase = definition.Declaration.Cases[i];
        var types = enumCase.Types
          .Select(t => TypeSymbol.FromNode(t, typeParameters, new DiagnosticBag(), null, table)).ToList();
        definition.Cases.Add(new EnumCaseInfo(enumCase.Name, i, types, enumCase, definition));
      }
    }

    return table;
  }

  // The prelude's Result, as a type with these arguments, when nothing
  // replaced it.
  private bool IsPreludeResult(TypeSymbol type) =>
    type is EnumTypeSymbol { Name: "Result" } result && _preludeEnums.Contains(result.Definition.Declaration);

  private IReadOnlyDictionary<string, EnumDefinition> _enumTypes => _enumTable;

  // Every case by the name the file uses it by (`Circle`, `shapes.Circle`).
  private readonly Dictionary<string, EnumCaseInfo> _caseTable = [];

  // The cases a `use` brought in, mapped to the name the `use` gave (the
  // module's alias, or the enum's own name), for unused warnings.
  private readonly Dictionary<string, string> _caseUseNames = [];

  // A case by the name the file uses, marking the `use` it came through.
  private EnumCaseInfo? FindCase(string name)
  {
    if (!_caseTable.TryGetValue(name, out var info))
    {
      return null;
    }

    if (_caseUseNames.TryGetValue(name, out var useName))
    {
      _usedUseNames.Add(useName);
    }

    return info;
  }

  // The pub enums a `use` brings in: each under the module's name, with its
  // cases as `shapes.Circle` (`prefix` is "shapes."), or one by itself with
  // its cases bare (`prefix` is ""), under its own name or a rename.
  private void UseEnum(EnumDefinition definition, string name, string prefix, string useName)
  {
    if (!_enumTable.TryAdd(name, definition))
    {
      return;
    }

    _structUseNames[name] = useName;
    foreach (var info in definition.Cases.Where(c => c.Name != ""))
    {
      if (_caseTable.TryAdd(prefix + info.Name, info))
      {
        _caseUseNames[prefix + info.Name] = useName;
      }
    }
  }

  internal IReadOnlyCollection<EnumDefinition> Enums => _enumTable.Values;

  // The cases and enums the file can use without a module's name.
  internal IEnumerable<(string Name, EnumCaseInfo Info)> CaseNames =>
    _caseTable.Where(c => !c.Key.Contains('.')).Select(c => (c.Key, c.Value));

  // Every struct and enum by each name the file can write it as
  // (`Point`, `common.Point`), with whether it is an enum and where it is
  // declared, for highlighting type names.
  // Every name a type can be written as, with its kind (struct, enum or
  // type alias).
  internal IEnumerable<(string Name, SymbolKind Kind, Span Declaration)> TypeNames =>
  [
    .. _structs.Select(s => (s.Key, SymbolKind.Struct, s.Value.Declaration.NameSpan)),
    .. _enumTable.Select(e => (e.Key, SymbolKind.Enum, e.Value.Declaration.NameSpan)),
    .. _typeAliases.Select(a => (a.Key, SymbolKind.TypeAlias, a.Value.Declaration.NameSpan)),
  ];

  internal IEnumerable<(string Name, EnumDefinition Definition)> EnumNames =>
    _enumTable.Where(e => !e.Key.Contains('.')).Select(e => (e.Key, e.Value));

  // Before the structs register their fields, so a field may hold an enum.
  private void RegisterEnumNames()
  {
    foreach (var (name, definition) in _preludeEnumTable)
    {
      if (_program.Enums.All(e => e.Name != name) && _program.Structs.All(s => s.Name != name))
      {
        _enumTable.TryAdd(name, definition);
      }
    }

    foreach (var declaration in _program.Enums.Where(e => e.Name != ""))
    {
      if (!char.IsUpper(declaration.Name[0]))
      {
        _diagnostics.Report($"an enum's name starts with a capital letter: '{declaration.Name}'",
          declaration.NameSpan, hint: $"write '{Capitalized(declaration.Name)}'");
      }

      var first = _program.Structs.FirstOrDefault(s => s.Name == declaration.Name)?.NameSpan
                  ?? (_enumTable.TryGetValue(declaration.Name, out var earlier) && !_preludeEnums.Contains(earlier.Declaration)
                    ? _structUseNames.ContainsKey(declaration.Name) ? UseSpanOf(declaration.Name) : earlier.Declaration.NameSpan
                    : null);
      if (first is not null)
      {
        _diagnostics.Report($"'{declaration.Name}' is already defined", declaration.NameSpan,
          related: [new DiagnosticLabel(first, "first defined here")]);
        continue;
      }

      var definition = new EnumDefinition(declaration.Name, declaration,
        [.. declaration.TypeParameters.Select(p => p.Name)]);
      _enumTable[declaration.Name] = definition;
      Record(declaration.NameSpan, declaration.Name, EnumVariable(definition));
    }
  }

  // After every type is registered, so a case may hold any of them; the
  // program's own first, so a prelude case of the same name gives way.
  private void RegisterEnumCases()
  {
    foreach (var definition in _enumTable.Values.Where(d => _program.Enums.Contains(d.Declaration)))
    {
      RegisterCases(definition, inPrelude: false);
    }

    foreach (var definition in _enumTable.Values.Where(d => _preludeEnums.Contains(d.Declaration)))
    {
      RegisterCases(definition, inPrelude: true);
    }
  }

  // A prelude case gives way to a program's name.
  private void RegisterCases(EnumDefinition definition, bool inPrelude)
  {
    // The prelude's cases were made with it; they only need their names.
    if (inPrelude)
    {
      foreach (var info in definition.Cases.Where(c => c.Name != ""))
      {
        if (!_caseTable.ContainsKey(info.Name) && _program.Structs.All(s => s.Name != info.Name))
        {
          _caseTable[info.Name] = info;
        }
      }

      return;
    }

    var typeParameters = definition.TypeParameters.ToHashSet();
    var declaration = definition.Declaration;
    for (var i = 0; i < declaration.Cases.Count; i++)
    {
      var enumCase = declaration.Cases[i];
      var types = enumCase.Types
        .Select(t => TypeSymbol.FromNode(t, typeParameters, _diagnostics, _structs, _enumTypes, _typeAliases))
        .ToList();
      var info = new EnumCaseInfo(enumCase.Name, i, types, enumCase, definition);
      definition.Cases.Add(info);
      if (enumCase.Name == "")
      {
        continue;
      }

      foreach (var type in enumCase.Types)
      {
        MarkTypeNames(type);
      }

      if (!char.IsUpper(enumCase.Name[0]))
      {
        _diagnostics.Report($"a case's name starts with a capital letter: '{enumCase.Name}'", enumCase.NameSpan,
          hint: $"write '{Capitalized(enumCase.Name)}'");
      }

      var first = _caseTable.TryGetValue(enumCase.Name, out var earlier)
        ? earlier.Declaration.NameSpan
        : _program.Structs.FirstOrDefault(s => s.Name == enumCase.Name)?.NameSpan;
      if (first is not null)
      {
        _diagnostics.Report($"'{enumCase.Name}' is already defined", enumCase.NameSpan,
          related: [new DiagnosticLabel(first, "first defined here")]);
        continue;
      }

      _caseTable[enumCase.Name] = info;
      Record(enumCase.NameSpan, enumCase.Name, CaseVariable(info, definition.Generic));
    }
  }

  // A Result says whether something worked; dropping one loses a failure
  // without a trace, so it is an error, as Rust's must_use is a lint.
  private void ReportIfResultThrownAway(Expression expression, TypeSymbol type)
  {
    if (IsPreludeResult(type))
    {
      _diagnostics.Report($"this {type} is thrown away", expression.Span,
        hint: "handle it with '>> match { … }', or bind it with '-> _' to drop it on purpose",
        fixes: [new DiagnosticFix("Drop it with '-> _'", [new TextChange(Span.Empty(expression.Span.End), " -> _")])]);
    }
  }

  // `x?`: an Ok's value, the Err returned from the function at once; or a
  // value that isn't none, none returned. So the function must return a
  // Result whose errors fit (or an optional); a lambda that infers its
  // return type counts the early return, as for `return`. At the top level
  // the compiler reports it.
  // What the operand of a `?` is wanted to be when its value is wanted as
  // `value`: a Result of it with the function's errors, or an optional.
  private TypeSymbol? TryWanted(TypeSymbol? value)
  {
    if (value is null || value == TypeSymbol.Unknown)
    {
      return null;
    }

    if (IsPreludeResult(_returnType ?? TypeSymbol.Unknown) && _returnType is EnumTypeSymbol returns)
    {
      return new EnumTypeSymbol(returns.Definition, [value, returns.TypeArguments[1]]);
    }

    return _returnType is OptionalTypeSymbol ? TypeSymbol.Optional(value) : null;
  }

  private TypeSymbol CheckTry(TryExpression e, TypeSymbol? wanted = null)
  {
    var operandType = wanted is null ? CheckExpression(e.Operand) : CheckExpression(e.Operand, wanted);
    // an optional of a type not known yet: what it holds, as free as an
    // unknown value is here
    if (IsOptionalOfHole(operandType, out var hole))
    {
      return hole;
    }

    var question = new Span(e.Span.End with { Index = e.Span.End.Index - 1, Column = e.Span.End.Column - 1 },
      e.Span.End);
    if (operandType == TypeSymbol.Unknown || operandType == TypeSymbol.Never)
    {
      return operandType;
    }

    if (IsPreludeResult(operandType) && operandType is EnumTypeSymbol result)
    {
      _resultOperators[e] = false;
      var error = result.TypeArguments[1];
      if (_returnType is null)
      {
        _inferredReturns?.Add((new EnumTypeSymbol(result.Definition, [TypeSymbol.Unknown, error]), e.Span));
      }
      else if (IsPreludeResult(_returnType) && _returnType is EnumTypeSymbol returns)
      {
        if (!TypeSymbol.IsAssignable(returns.TypeArguments[1], error))
        {
          _diagnostics.Report($"'?' passes on an Err of {error}, but the function's errors are {returns.TypeArguments[1]}",
            question);
        }
      }
      else if (_returnType != TypeSymbol.Unknown)
      {
        _diagnostics.Report($"'?' passes an Err on, so the function must return a Result, not {_returnType}",
          question);
      }

      return result.TypeArguments[0];
    }

    if (operandType is OptionalTypeSymbol || operandType == TypeSymbol.None)
    {
      if (_returnType is null)
      {
        _inferredReturns?.Add((TypeSymbol.None, e.Span));
      }
      else if (_returnType is not OptionalTypeSymbol && _returnType != TypeSymbol.None
               && _returnType != TypeSymbol.Unknown)
      {
        _diagnostics.Report($"'?' passes none on, so the function must return an optional, not {_returnType}",
          question);
      }

      return operandType is OptionalTypeSymbol optional ? optional.Inner : TypeSymbol.Never;
    }

    _diagnostics.Report($"'?' needs a Result or an optional, found {operandType}", question);
    return TypeSymbol.Unknown;
  }

  private static string Capitalized(string name) => $"{char.ToUpperInvariant(name[0])}{name[1..]}";

  private static Variable EnumVariable(EnumDefinition definition) =>
    new(definition.Generic, false, SymbolKind.Enum, definition.Declaration.NameSpan);

  private static Variable CaseVariable(EnumCaseInfo info, TypeSymbol type) =>
    new(type, false, SymbolKind.Case, info.Declaration.NameSpan);

  // The case a call creates: `Circle(…)` where no local or function of that
  // name hides it.
  private EnumCaseInfo? CaseCreatedBy(CallExpression e) => e.Callee switch
  {
    NameExpression name when IsFreeForType(name.Name) => FindCase(name.Name),
    FieldExpression field when CalleeName(field) is { } path && Lookup(path[..path.IndexOf('.')]) is null
      => FindCase(path),
    _ => null,
  };

  // What a value of this case's enum is expected to be, from where it goes,
  // for the type arguments the case's own values don't give.
  private static Dictionary<string, TypeSymbol> ExpectedArguments(EnumDefinition definition, TypeSymbol? expected)
  {
    var bindings = new Dictionary<string, TypeSymbol>();
    var inner = expected is OptionalTypeSymbol optional ? optional.Inner : expected;
    if (inner is EnumTypeSymbol expectedEnum && ReferenceEquals(expectedEnum.Definition, definition))
    {
      foreach (var (parameter, argument) in definition.TypeParameters.Zip(expectedEnum.TypeArguments))
      {
        if (argument != TypeSymbol.Unknown)
        {
          bindings[parameter] = argument;
        }
      }
    }

    return bindings;
  }

  private static EnumTypeSymbol Instantiated(EnumDefinition definition, Dictionary<string, TypeSymbol> bindings) =>
    new(definition, [.. definition.TypeParameters.Select(p => bindings.GetValueOrDefault(p, TypeSymbol.Unknown))]);

  // `Circle(2)`: each value of the case's type, its count right; a generic
  // enum's arguments come from the values, then from what is expected.
  private TypeSymbol CheckCaseCreation(CallExpression e, EnumCaseInfo info, TypeSymbol? expected)
  {
    var definition = info.Enum;
    var bindings = new Dictionary<string, TypeSymbol>();
    var declared = info.Types;
    var valueNames = info.Declaration.ValueNames;
    // Each argument's value's place in the case (by name for a case whose
    // values have names), -1 for one that has none.
    var places = valueNames is null
      ? Enumerable.Range(0, e.Arguments.Count).Select(i => i < declared.Count ? i : -1).ToList()
      : NamedPlaces(e, info, valueNames);
    if (declared.Count == 0)
    {
      _diagnostics.Report($"'{info.Name}' holds no values: write '{info.Name}'", e.Span);
    }
    else if (valueNames is null && e.Arguments.Count != declared.Count)
    {
      _diagnostics.Report(
        $"'{info.Name}' takes {declared.Count} value{(declared.Count == 1 ? "" : "s")}, got {e.Arguments.Count}",
        e.Span,
        related: [new DiagnosticLabel(info.Declaration.Span, $"'{info.Name}' is declared here")]);
    }

    var fromContext = ExpectedArguments(definition, expected);
    var checks = new List<(TypeSymbol Declared, TypeSymbol Actual, Span Span)>();
    for (var i = 0; i < e.Arguments.Count; i++)
    {
      var argument = e.Arguments[i];
      if (argument is NamedArgumentExpression named)
      {
        if (valueNames is null)
        {
          _diagnostics.Report($"a case's values have no names: write {info.Name}(value)", named.NameSpan);
        }

        argument = named.Value;
      }

      var place = places[i];
      if (place < 0)
      {
        CheckExpression(argument);
        continue;
      }

      var expectedValue = TypeSymbol.Substitute(declared[place],
        bindings.Concat(fromContext.Where(b => !bindings.ContainsKey(b.Key))).ToDictionary());
      var actual = CheckExpression(argument, expectedValue);
      Unify(declared[place], actual, bindings);
      checks.Add((declared[place], actual, argument.Span));
    }

    foreach (var (parameter, argument) in fromContext)
    {
      bindings.TryAdd(parameter, argument);
    }

    foreach (var (declaredType, actual, span) in checks)
    {
      Expect(TypeSymbol.Substitute(declaredType, bindings), actual, span);
    }

    var created = Instantiated(definition, bindings);
    Record(CalleeNameSpan(e.Callee) ?? e.Callee.Span, info.Name, CaseVariable(info, created));
    return created;
  }

  // `Rect(width: …, height: …)`
  private static string NamedForm(EnumCaseInfo info, IReadOnlyList<ValueName> valueNames) =>
    $"{info.Name}({string.Join(", ", valueNames.Select(n => $"{n.Text}: …"))})";

  // `Rect(width: 3, height: 4)`: each argument's value's place, every value
  // named once and none left out, as a struct's fields are.
  private List<int> NamedPlaces(CallExpression e, EnumCaseInfo info, IReadOnlyList<ValueName> valueNames)
  {
    var names = valueNames.Select(n => n.Text).ToList();
    var places = new List<int>();
    var given = new HashSet<string>();
    var reported = false;
    foreach (var argument in e.Arguments)
    {
      if (argument is not NamedArgumentExpression named)
      {
        if (!reported)
        {
          _diagnostics.Report($"'{info.Name}' names its values: write {NamedForm(info, valueNames)}", argument.Span);
          reported = true;
        }

        places.Add(-1);
        continue;
      }

      var place = names.IndexOf(named.Name);
      if (place < 0)
      {
        _diagnostics.ReportNear($"'{info.Name}' has no value '{named.Name}'", named.NameSpan, named.Name, names,
          related: [new DiagnosticLabel(info.Declaration.Span, $"'{info.Name}' is declared here")]);
      }
      else if (!given.Add(named.Name))
      {
        _diagnostics.Report($"'{named.Name}' is given twice", named.NameSpan);
        place = -1;
      }

      places.Add(place);
    }

    var missing = names.Where(n => !given.Contains(n)).Select(n => $"'{n}'").ToList();
    if (missing.Count > 0 && e.Arguments.All(a => a is NamedArgumentExpression))
    {
      _diagnostics.Report($"{info.Name} is missing {JoinedWithAnd(missing)}", e.Span,
        related: [new DiagnosticLabel(info.Declaration.Span, $"'{info.Name}' is declared here")],
        fixes: [MissingNamesFix(e, [.. missing.Select(m => m.Trim('\''))], missing.Count == 1 ? "Add the missing value" : "Add the missing values")]);
    }

    return places;
  }

  // A case named on its own: `Red` is a value of its enum, and a case
  // holding values is a function that makes one (`xs >> lists.map(Ok)`),
  // whose types come from where it is used, as a lambda's do.
  private TypeSymbol CheckCaseName(EnumCaseInfo info, Span nameSpan, TypeSymbol? expected)
  {
    if (info.Types.Count == 0)
    {
      var created = Instantiated(info.Enum, ExpectedArguments(info.Enum, expected));
      Record(nameSpan, info.Name, CaseVariable(info, created));
      return created;
    }

    var expectedFunction = expected as FunctionTypeSymbol;
    var bindings = ExpectedArguments(info.Enum, expectedFunction?.ReturnType);
    if (expected is null)
    {
      // as a value nothing gives a type to: holes, which how it is used
      // fills (`Err -> fail`, then `"no" >> fail`)
      foreach (var parameter in info.Enum.TypeParameters)
      {
        bindings.TryAdd(parameter, NewHole());
      }
    }

    if (expectedFunction is not null && expectedFunction.Parameters.Count == info.Types.Count)
    {
      for (var i = 0; i < info.Types.Count; i++)
      {
        Unify(info.Types[i], expectedFunction.Parameters[i], bindings);
      }
    }

    var function = new FunctionTypeSymbol([.. info.Types.Select(t => TypeSymbol.Substitute(t, bindings))],
      Instantiated(info.Enum, bindings));
    Record(nameSpan, info.Name, CaseVariable(info, function));
    return function;
  }

  // Each `?>>` and `??` over a Result, for the compiler: for a `?>>`,
  // whether the stage's value is wrapped in Ok (false when the stage gives a
  // Result itself).
  private readonly Dictionary<Expression, bool> _resultOperators = new(ReferenceEqualityComparer.Instance);

  internal IReadOnlyDictionary<Expression, bool> ResultOperators => _resultOperators;

  // `value ?>> stage` on a Result: the stage gets the Ok's value, and Err
  // passes on as it is; the whole is a Result with the stage's value, or the
  // stage's own Result (as `T??` is `T?`), whose error type must agree.
  private TypeSymbol CheckResultPipe(OptionalPipeExpression e, EnumTypeSymbol valueType)
  {
    _pipedValueTypes.Push(valueType.TypeArguments[0]);
    var stageType = CheckExpression(e.Stage);
    _pipedValueTypes.Pop();

    var error = valueType.TypeArguments[1];
    TypeSymbol result;
    if (IsPreludeResult(stageType) && stageType is EnumTypeSymbol stageResult)
    {
      _resultOperators[e] = false;
      var stageError = stageResult.TypeArguments[1];
      if (JoinInferring(error, stageError) is not { } joined)
      {
        _diagnostics.Report($"expected a Result whose error is {error}, found {stageType}",
          e.Stage is CallExpression call ? call.Callee.Span : e.Stage.Span);
        joined = error;
      }

      result = new EnumTypeSymbol(valueType.Definition, [stageResult.TypeArguments[0], joined]);
    }
    else
    {
      _resultOperators[e] = true;
      result = new EnumTypeSymbol(valueType.Definition, [stageType, error]);
    }

    if (_stages.Count > 0 && _stages[^1].End == e.Stage.Span.End)
    {
      _stages[^1] = _stages[^1] with { Type = result };
    }

    return result;
  }

  private EnumCaseInfo? CaseNamed(Expression expression) => expression switch
  {
    NameExpression name when IsFreeForType(name.Name) => FindCase(name.Name),
    FieldExpression field when CalleeName(field) is { } path && Lookup(path[..path.IndexOf('.')]) is null
      => FindCase(path),
    _ => null,
  };

  private TypeSymbol CheckMatch(MatchExpression e, TypeSymbol? expected)
  {
    var valueType = Seen(CheckExpression(e.Value));
    var type = TypeSymbol.Never;
    (TypeSymbol Type, Span Span)? first = null;
    var noneCovered = false;
    foreach (var arm in e.Arms)
    {
      // After a `none` arm, a name sees the value without its none.
      var armValueType = noneCovered && valueType is OptionalTypeSymbol optional ? optional.Inner : valueType;
      var names = new List<(string Name, Span Span, TypeSymbol Type)>();
      if (OrPatterns.Count(arm.Pattern) > OrPatterns.MaxAlternatives)
      {
        _diagnostics.Report(
          $"this pattern stands for more than {OrPatterns.MaxAlternatives} patterns once its '|'s are spread out",
          arm.Pattern.Span, hint: "split it into several arms");
      }

      CheckPattern(arm.Pattern, valueType, names, armValueType);
      noneCovered |= TopAlternatives(arm.Pattern).Any(a => a is LiteralPattern { Value: NoneLiteralExpression });

      PushScope([], arm.Body.Span.End);
      foreach (var (name, span, nameType) in names)
      {
        Declare(name, span, nameType, false);
        // the name as written in the other alternatives (of nested ones
        // too) is the same one
        var places = new Stack<Span>([span]);
        while (places.TryPop(out var place))
        {
          if (_alternateNames.Remove(place, out var others))
          {
            foreach (var other in others)
            {
              Record(other, name, _scopes[^1][name]);
              places.Push(other);
            }
          }
        }
      }

      var armType = CheckExpression(arm.Body, expected);
      PopScope();

      if (JoinInferring(type, armType) is { } joined)
      {
        type = joined;
        if (first is null && armType != TypeSymbol.Never)
        {
          first = (armType, ValueSpan(arm.Body));
        }
      }
      else
      {
        var (shownType, shownArm) = Shown(type, armType);
        _diagnostics.Report($"the arms of a match have different types: {shownType} and {shownArm}", ValueSpan(arm.Body),
          related: first is { } f ? [new DiagnosticLabel(f.Span, $"this is {f.Type}")] : null);
      }
    }

    var (reached, deadAlternatives, missing) = MatchCoverage(valueType, [.. e.Arms.Select(a => a.Pattern)]);
    for (var i = 0; i < e.Arms.Count; i++)
    {
      if (!reached[i])
      {
        Warn("this arm is never reached: the arms above already cover what it matches", e.Arms[i].Pattern.Span,
          unnecessary: true);
      }
    }

    foreach (var span in deadAlternatives)
    {
      Warn("this alternative is never reached: the patterns before it already cover what it matches", span,
        unnecessary: true);
    }

    if (valueType != TypeSymbol.Unknown && valueType != TypeSymbol.Never && missing.Count > 0)
    {
      var enumerable = missing.All(m => !m.StartsWith("every ", StringComparison.Ordinal));
      _diagnostics.Report($"this match doesn't cover {JoinedWithAnd(missing)}", e.KeywordSpan,
        hint: enumerable && missing.Count > 1 ? "add an arm for each, or '_ { … }' for the rest"
          : enumerable ? $"add an arm for {missing[0]}, or '_ {{ … }}' for the rest"
          : "add a '_ { … }' arm for the rest",
        fixes: MissingArmFixes(e, enumerable ? missing : []));
    }

    if (valueType != TypeSymbol.Unknown && valueType != TypeSymbol.Never)
    {
      // an arm still being typed (its pattern written, its body not yet)
      // doesn't count as covering anything
      var typed = e.Arms.Where(a => a.Body.Span.Start.Index < a.Body.Span.End.Index).ToList();
      var open = typed.Count == e.Arms.Count
        ? missing
        : MatchCoverage(valueType, [.. typed.Select(a => a.Pattern)]).Missing;
      _matches.Add(new CheckedMatch(e.Span, [.. typed.Select(a => a.Body.Span)],
        [.. open.Where(m => !m.StartsWith("every ", StringComparison.Ordinal))]));
    }

    RecordStage(e.Span, type);
    return type;
  }

  private static string JoinedWithAnd(IReadOnlyList<string> items) =>
    items.Count == 1 ? items[0] : $"{string.Join(", ", items.Take(items.Count - 1))} and {items[^1]}";

  // The alternatives of a pattern at the top of an arm: `A | B` gives A and
  // B, any other pattern itself.
  private static IReadOnlyList<Pattern> TopAlternatives(Pattern pattern) =>
    pattern is OrPattern or ? or.Alternatives : [pattern];

  // For a name bound by every alternative of an or-pattern, where the first
  // alternative binds it, the places the others do: recorded as uses of the
  // one variable once it is declared, so the editor sees them as one name.
  private readonly Dictionary<Span, List<Span>> _alternateNames = [];

  // Checks a pattern against the type of the value it is matched with,
  // collecting the names it binds with their types. `narrowed`, for an arm's
  // own pattern (and its alternatives), is the value as the arms above left
  // it, without its none after a `none` arm, which a bare name binds.
  private void CheckPattern(Pattern pattern, TypeSymbol type, List<(string Name, Span Span, TypeSymbol Type)> names,
    TypeSymbol? narrowed = null)
  {
    switch (pattern)
    {
      case WildcardPattern:
        break;
      case BindingPattern p:
        if (names.Any(n => n.Name == p.Name))
        {
          _diagnostics.Report($"'{p.Name}' is bound twice in this pattern", p.Span);
          break;
        }

        names.Add((p.Name, p.Span, narrowed ?? type));
        break;
      case OrPattern p:
        CheckAlternatives(p, type, names, narrowed);
        break;
      case LiteralPattern p:
        Expect(type, CheckExpression(p.Value), p.Span);
        break;
      case TuplePattern p:
      {
        var inner = type is OptionalTypeSymbol optional ? optional.Inner : type;
        IReadOnlyList<TypeSymbol> items;
        if (inner is TupleTypeSymbol tuple && tuple.Elements.Count == p.Elements.Count)
        {
          items = tuple.Elements;
        }
        else
        {
          if (inner is TupleTypeSymbol other)
          {
            _diagnostics.Report($"this {other} has {other.Elements.Count} items, the pattern has {p.Elements.Count}",
              p.Span);
          }
          else if (inner != TypeSymbol.Unknown && inner != TypeSymbol.Never)
          {
            _diagnostics.Report($"expected {type}, found a tuple", p.Span);
          }

          items = Enumerable.Repeat(TypeSymbol.Unknown, p.Elements.Count).ToList();
        }

        for (var i = 0; i < p.Elements.Count; i++)
        {
          CheckPattern(p.Elements[i], items[i], names);
        }

        break;
      }
      case ListPattern p:
      {
        // As a tuple pattern, it may match an optional list: none fits no
        // list pattern.
        var inner = type is OptionalTypeSymbol optional ? optional.Inner : type;
        var element = TypeSymbol.Unknown;
        if (inner is ListTypeSymbol list)
        {
          element = list.Element;
        }
        else if (inner != TypeSymbol.Unknown && inner != TypeSymbol.Never)
        {
          _diagnostics.Report($"expected {type}, found a list", p.Span);
        }

        foreach (var item in p.Prefix)
        {
          CheckPattern(item, element, names);
        }

        // the items between, as a list of the same type
        if (p.Rest is { Name: { } restName } rest)
        {
          CheckPattern(new BindingPattern(restName, rest.NameSpan), inner is ListTypeSymbol ? inner : TypeSymbol.Unknown,
            names);
        }

        foreach (var item in p.Suffix)
        {
          CheckPattern(item, element, names);
        }

        break;
      }
      case CasePattern p:
      {
        var arguments = p.Arguments ?? [];
        if (FindCase(p.Name) is not { } info)
        {
          // The compiler reports it; the names inside still exist.
          foreach (var argument in arguments)
          {
            CheckPattern(argument, TypeSymbol.Unknown, names);
          }

          break;
        }

        var inner = type is OptionalTypeSymbol optional ? optional.Inner : type;
        EnumTypeSymbol enumType;
        if (inner is EnumTypeSymbol actual && ReferenceEquals(actual.Definition, info.Enum))
        {
          enumType = actual;
        }
        else
        {
          if (inner != TypeSymbol.Unknown && inner != TypeSymbol.Never)
          {
            _diagnostics.Report($"expected {type}, found {info.Enum.Name}", p.NameSpan);
          }

          enumType = info.Enum.Unspecified;
        }

        Record(p.NameSpan, info.Name, CaseVariable(info, enumType));
        var values = enumType.ValueTypes(info);
        if (info.Declaration.ValueNames is { } valueNames)
        {
          CheckNamedPattern(p, info, valueNames, values, names);
          break;
        }

        if (p.Arguments is null && values.Count > 0)
        {
          _diagnostics.Report(
            $"'{info.Name}' holds {values.Count} value{(values.Count == 1 ? "" : "s")}: match it as {info.Written}",
            p.Span);
        }
        else if (p.Arguments is not null && values.Count == 0)
        {
          _diagnostics.Report($"'{info.Name}' holds no values: write '{info.Name}'", p.Span);
        }
        else if (p.Arguments is not null && p.Arguments.Count != values.Count)
        {
          _diagnostics.Report(
            $"'{info.Name}' holds {values.Count} value{(values.Count == 1 ? "" : "s")}, "
            + $"the pattern has {p.Arguments.Count}", p.Span,
            related: [new DiagnosticLabel(info.Declaration.Span, $"'{info.Name}' is declared here")]);
        }

        for (var i = 0; i < arguments.Count; i++)
        {
          var argument = arguments[i];
          if (argument is NamedPattern named)
          {
            _diagnostics.Report($"'{info.Name}' takes its values by position: match it as {info.Written}",
              named.NameSpan);
            argument = named.Pattern;
          }

          CheckPattern(argument, i < values.Count ? values[i] : TypeSymbol.Unknown, names);
        }

        break;
      }
      case NamedPattern p:
        // Only inside a case pattern, which handles it.
        CheckPattern(p.Pattern, type, names);
        break;
    }
  }

  // Every alternative binds the same names with the same types, since the
  // arm's body can't tell which one matched; the first alternative's are the
  // names, and where the others bind them is kept for the editor.
  private void CheckAlternatives(OrPattern p, TypeSymbol type, List<(string Name, Span Span, TypeSymbol Type)> names,
    TypeSymbol? narrowed)
  {
    const string Hint = "every alternative of a '|' pattern binds the same names";
    List<(string Name, Span Span, TypeSymbol Type)>? first = null;
    foreach (var alternative in p.Alternatives)
    {
      var bound = new List<(string Name, Span Span, TypeSymbol Type)>();
      CheckPattern(alternative, type, bound, narrowed);
      if (first is null)
      {
        first = bound;
        continue;
      }

      foreach (var (name, span, nameType) in bound)
      {
        if (first.FirstOrDefault(n => n.Name == name) is not { Name: not null } original)
        {
          _diagnostics.Report($"'{name}' isn't bound by the first alternative", span, hint: Hint);
          continue;
        }

        var (shown, shownOriginal) = Shown(nameType, original.Type);
        if (!TypeSymbol.IsAssignable(original.Type, nameType) || !TypeSymbol.IsAssignable(nameType, original.Type))
        {
          _diagnostics.Report($"'{name}' is {shown} here, but {shownOriginal} in the first alternative", span,
            related: [new DiagnosticLabel(original.Span, $"'{name}' is {shownOriginal} here")]);
        }

        if (!_alternateNames.TryGetValue(original.Span, out var others))
        {
          _alternateNames[original.Span] = others = [];
        }

        others.Add(span);
      }

      foreach (var (name, _, _) in first.Where(n => bound.All(b => b.Name != n.Name)))
      {
        _diagnostics.Report($"this alternative doesn't bind '{name}', which the first one does", alternative.Span,
          hint: Hint);
      }
    }

    foreach (var bound in first ?? [])
    {
      if (names.Any(n => n.Name == bound.Name))
      {
        _diagnostics.Report($"'{bound.Name}' is bound twice in this pattern", bound.Span);
        continue;
      }

      names.Add(bound);
    }
  }

  // `Rect(width: w)`, `Rect(width, height)`, `Rect`: the values it names,
  // each once, the rest left out.
  private void CheckNamedPattern(CasePattern p, EnumCaseInfo info, IReadOnlyList<ValueName> valueNames,
    IReadOnlyList<TypeSymbol> values, List<(string Name, Span Span, TypeSymbol Type)> names)
  {
    var seen = new HashSet<string>();
    var reported = false;
    foreach (var argument in p.Arguments ?? [])
    {
      var (name, nameSpan, inner) = argument switch
      {
        NamedPattern n => (n.Name, n.NameSpan, n.Pattern),
        BindingPattern b => (b.Name, b.Span, (Pattern)b),
        _ => ((string?)null, argument.Span, argument),
      };
      if (name is null)
      {
        if (!reported)
        {
          _diagnostics.Report($"'{info.Name}' names its values: match them by name, as {NamedForm(info, valueNames)}",
            argument.Span);
          reported = true;
        }

        CheckPattern(inner, TypeSymbol.Unknown, names);
        continue;
      }

      var index = valueNames.ToList().FindIndex(n => n.Text == name);
      if (index < 0)
      {
        _diagnostics.Report($"'{info.Name}' has no value '{name}'", nameSpan,
          hint: argument is BindingPattern
            ? $"name the value it binds: {info.Name}({valueNames[0].Text}: {name})"
            : null,
          related: [new DiagnosticLabel(info.Declaration.Span, $"'{info.Name}' is declared here")]);
        CheckPattern(inner, TypeSymbol.Unknown, names);
        continue;
      }

      if (!seen.Add(name))
      {
        _diagnostics.Report($"'{name}' is matched twice", nameSpan);
        continue;
      }

      CheckPattern(inner, values[index], names);
    }
  }
}
