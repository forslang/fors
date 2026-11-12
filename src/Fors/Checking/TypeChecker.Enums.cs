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
  internal IEnumerable<(string Name, bool IsEnum, Span Declaration)> TypeNames =>
  [
    .. _structs.Select(s => (s.Key, false, s.Value.Declaration.NameSpan)),
    .. _enumTable.Select(e => (e.Key, true, e.Value.Declaration.NameSpan)),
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
        .Select(t => TypeSymbol.FromNode(t, typeParameters, _diagnostics, _structs, _enumTypes))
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
  private TypeSymbol CheckTry(TryExpression e)
  {
    var operandType = CheckExpression(e.Operand);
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
    NameExpression name when Lookup(name.Name) is null => FindCase(name.Name),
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
    if (declared.Count == 0)
    {
      _diagnostics.Report($"'{info.Name}' holds no values: write '{info.Name}'", e.Span);
    }
    else if (e.Arguments.Count != declared.Count)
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
        _diagnostics.Report($"a case's values have no names: write {info.Name}(value)", named.NameSpan);
        argument = named.Value;
      }

      if (i >= declared.Count)
      {
        CheckExpression(argument);
        continue;
      }

      var expectedValue = TypeSymbol.Substitute(declared[i],
        bindings.Concat(fromContext.Where(b => !bindings.ContainsKey(b.Key))).ToDictionary());
      var actual = CheckExpression(argument, expectedValue);
      Unify(declared[i], actual, bindings);
      checks.Add((declared[i], actual, argument.Span));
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
      if (TypeSymbol.Join(error, stageError) is not { } joined)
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
    NameExpression name when Lookup(name.Name) is null => FindCase(name.Name),
    FieldExpression field when CalleeName(field) is { } path && Lookup(path[..path.IndexOf('.')]) is null
      => FindCase(path),
    _ => null,
  };

  private TypeSymbol CheckMatch(MatchExpression e, TypeSymbol? expected)
  {
    var valueType = CheckExpression(e.Value);
    var coverage = new Coverage(valueType);
    var type = TypeSymbol.Never;
    (TypeSymbol Type, Span Span)? first = null;
    foreach (var arm in e.Arms)
    {
      // After a `none` arm, a name sees the value without its none.
      var armValueType = coverage.NoneCovered && valueType is OptionalTypeSymbol optional ? optional.Inner : valueType;
      var names = new List<(string Name, Span Span, TypeSymbol Type)>();
      CheckPattern(arm.Pattern, arm.Pattern is BindingPattern ? armValueType : valueType, names);
      if (!coverage.Add(arm.Pattern, _caseTable))
      {
        Warn("this arm is never reached: the arms above already cover what it matches", arm.Pattern.Span,
          unnecessary: true);
      }

      PushScope([], arm.Body.Span.End);
      foreach (var (name, span, nameType) in names)
      {
        Declare(name, span, nameType, false);
      }

      var armType = CheckExpression(arm.Body, expected);
      PopScope();

      if (TypeSymbol.Join(type, armType) is { } joined)
      {
        type = joined;
        if (first is null && armType != TypeSymbol.Never)
        {
          first = (armType, ValueSpan(arm.Body));
        }
      }
      else
      {
        _diagnostics.Report($"the arms of a match have different types: {type} and {armType}", ValueSpan(arm.Body),
          related: first is { } f ? [new DiagnosticLabel(f.Span, $"this is {f.Type}")] : null);
      }
    }

    if (coverage.Missing() is { Count: > 0 } missing)
    {
      var enumerable = missing.All(m => !m.StartsWith("every ", StringComparison.Ordinal));
      _diagnostics.Report($"this match doesn't cover {JoinedWithAnd(missing)}", e.KeywordSpan,
        hint: enumerable && missing.Count > 1 ? "add an arm for each, or '_ { … }' for the rest"
          : enumerable ? $"add an arm for {missing[0]}, or '_ {{ … }}' for the rest"
          : "add a '_ { … }' arm for the rest");
    }

    RecordStage(e.Span, type);
    return type;
  }

  private static string JoinedWithAnd(IReadOnlyList<string> items) =>
    items.Count == 1 ? items[0] : $"{string.Join(", ", items.Take(items.Count - 1))} and {items[^1]}";

  // Checks a pattern against the type of the value it is matched with,
  // collecting the names it binds with their types.
  private void CheckPattern(Pattern pattern, TypeSymbol type, List<(string Name, Span Span, TypeSymbol Type)> names)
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

        names.Add((p.Name, p.Span, type));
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
          CheckPattern(arguments[i], i < values.Count ? values[i] : TypeSymbol.Unknown, names);
        }

        break;
      }
    }
  }

  // Which values a match's arms cover so far, to warn about an arm that adds
  // nothing and report what none covers. A case counts as covered by an arm
  // whose patterns inside it fit anything (names and `_`); with other
  // patterns inside, it is covered only partly, so it needs another arm.
  private sealed class Coverage
  {
    private readonly TypeSymbol _inner;

    private readonly bool _needsNone;

    private bool _fitsAnything;

    private readonly List<EnumCaseInfo>? _cases;

    private readonly HashSet<string> _coveredCases = [];

    private readonly HashSet<string> _literals = [];

    public bool NoneCovered { get; private set; }

    public Coverage(TypeSymbol type)
    {
      _needsNone = type is OptionalTypeSymbol || type == TypeSymbol.None;
      _inner = type is OptionalTypeSymbol optional ? optional.Inner : type;
      if (_inner is EnumTypeSymbol enumType)
      {
        _cases = enumType.Definition.Cases;
      }
    }

    // Whether the arm matches anything the arms before it didn't.
    public bool Add(Pattern pattern, IReadOnlyDictionary<string, EnumCaseInfo> cases)
    {
      if (_fitsAnything)
      {
        return false;
      }

      switch (pattern)
      {
        case WildcardPattern or BindingPattern:
          _fitsAnything = true;
          return true;
        // A tuple of names and `_` fits any tuple; with other patterns inside
        // it covers only part, so a `_` arm is needed for the rest.
        case TuplePattern p when FitsAnything(p):
          _fitsAnything = true;
          return true;
        case LiteralPattern { Value: NoneLiteralExpression }:
          if (NoneCovered)
          {
            return false;
          }

          NoneCovered = true;
          return true;
        case LiteralPattern p:
          return _literals.Add(Syntax.Printer.Print(p.Value));
        case CasePattern p when cases.TryGetValue(p.Name, out var info):
          if (_coveredCases.Contains(info.Name))
          {
            return false;
          }

          if ((p.Arguments ?? []).All(FitsAnything))
          {
            _coveredCases.Add(info.Name);
          }

          return true;
        default:
          return true;
      }
    }

    private static bool FitsAnything(Pattern pattern) =>
      pattern switch
      {
        WildcardPattern or BindingPattern => true,
        TuplePattern tuple => tuple.Elements.All(FitsAnything),
        _ => false,
      };

    // What no arm covers: the cases left (written as patterns), `true` or
    // `false`, `none`, or "every T" for a type whose values can't be listed.
    public List<string> Missing()
    {
      if (_fitsAnything)
      {
        return [];
      }

      var missing = new List<string>();
      if (_needsNone && !NoneCovered)
      {
        missing.Add("none");
      }

      if (_cases is not null)
      {
        missing.AddRange(_cases.Where(c => !_coveredCases.Contains(c.Name)).Select(c => c.Written));
      }
      else if (_inner == TypeSymbol.Bool)
      {
        missing.AddRange(new[] { "true", "false" }.Where(b => !_literals.Contains(b)));
      }
      else if (_inner != TypeSymbol.Unknown && _inner != TypeSymbol.Never && _inner != TypeSymbol.None)
      {
        missing.Add($"every {_inner}");
      }

      return missing;
    }
  }
}
