using Fors.Syntax;

namespace Fors.Checking;

// Structs: `struct Point { x: int, y: int = 0 }` declares a type with named
// fields, `Point(x: 1)` creates one (every field by name, a missing one
// only if it has a default), `p.x` reads a field, `p with(x: 2)` gives a
// copy with fields changed, and `v => p.x` changes a mut variable's field.
// A generic struct (`struct LogLine[T] { value: T }`) gets its type
// arguments from the fields it is created with, as a generic call does.
internal partial class TypeChecker
{
  private TypeTable<StructDefinition>? _structTable;

  private TypeTable<StructDefinition> _structs => _structTable ??= new TypeTable<StructDefinition>(StructFound);

  // The struct names a `use` brought in, mapped to the name the `use` gave
  // (the module's alias, or the struct's own name), for unused warnings.
  private readonly Dictionary<string, string> _structUseNames = [];

  internal IReadOnlyCollection<StructDefinition> Structs => _structs.Values;

  // Every struct first, so a field (or a function) can name any of them, in
  // any order; then their fields.
  private void RegisterStructs()
  {
    foreach (var declaration in _program.Structs)
    {
      if (declaration.Name == "")
      {
        continue;
      }

      if (!char.IsUpper(declaration.Name[0]))
      {
        _diagnostics.Report($"a struct's name starts with a capital letter: '{declaration.Name}'",
          declaration.NameSpan, hint: $"write '{char.ToUpperInvariant(declaration.Name[0])}{declaration.Name[1..]}'");
      }

      var typeParameters = declaration.TypeParameters.Select(p => p.Name).ToList();
      if (!_structs.TryAdd(declaration.Name, new StructDefinition(declaration.Name, declaration, typeParameters)))
      {
        var first = _structs[declaration.Name];
        _diagnostics.Report($"'{declaration.Name}' is already defined", declaration.NameSpan,
          related: [new DiagnosticLabel(
            _structUseNames.ContainsKey(declaration.Name) ? UseSpanOf(declaration.Name) : first.Declaration.NameSpan,
            "first defined here")]);
        continue;
      }

      Record(declaration.NameSpan, declaration.Name, StructVariable(_structs[declaration.Name]));
    }

    foreach (var structType in _structs.Values.Where(s => _program.Structs.Contains(s.Declaration)))
    {
      var typeParameters = structType.TypeParameters.ToHashSet();
      // `..Article`: its fields are in already; the name still counts as used
      foreach (var embed in structType.Declaration.Copied)
      {
        _ = TypeSymbol.FromNode(embed.Type, typeParameters, new DiagnosticBag(), _structs, _enumTypes, _typeAliases);
        MarkTypeNames(embed.Type);
      }

      foreach (var field in structType.Declaration.Fields)
      {
        if (field.Name == "")
        {
          continue;
        }

        var type = TypeSymbol.FromNode(field.Type, typeParameters, _diagnostics, _structs, _enumTypes, _typeAliases);
        MarkTypeNames(field.Type);
        if (structType.Fields.FirstOrDefault(f => f.Name == field.Name) is { } earlier)
        {
          _diagnostics.Report($"'{field.Name}' is already a field of {structType.Name}", field.NameSpan,
            related: [new DiagnosticLabel(earlier.NameSpan, "first declared here")]);
          continue;
        }

        if (field.Default is { } value)
        {
          _pendingDefaults.Add((structType, field.Name, value, type));
        }

        var structField = new StructField(field.Name, type, field.Default is not null, field.NameSpan);
        structType.Fields.Add(structField);
        Record(field.NameSpan, field.Name, FieldVariable(structField));
      }
    }
  }

  // Defaults are checked once the file's enum cases are in too, since one
  // may be a case (`color: Color = Red`).
  private readonly List<(StructDefinition Owner, string Field, Expression Value, TypeSymbol Type)> _pendingDefaults = [];

  private void CheckDefaults()
  {
    foreach (var (owner, field, value, type) in _pendingDefaults)
    {
      if (!IsConstant(value))
      {
        _diagnostics.Report("a field's default must be a value, not code to run", value.Span,
          hint: "a literal, or a list, map, tuple, struct or case made of them");
      }
      else if (Loops(owner.Declaration, field, []) is { } made)
      {
        _diagnostics.Report($"making this default makes {made}, which needs this default again, for ever",
          value.Span, hint: "give the field that leads back here a value, such as none, or leave the default out");
      }

      Expect(type, CheckExpression(value, type), value.Span);
    }

    _pendingDefaults.Clear();
  }

  // A value built only from values: a literal, a negative number, a list,
  // map or tuple of them, a struct or enum case made of them (`Counter()`,
  // `Point(x: 1)`, `Red`), or `bytes` of a literal, since bytes have none of
  // their own. What a default may be, since it is part of the type's
  // description, not code to run; each backend works it out once.
  private bool IsConstant(Expression expression) => expression switch
  {
    CallExpression when BytesLiterals.ValueOf(expression) is not null => true,
    IntLiteralExpression or FloatLiteralExpression or StringLiteralExpression or BoolLiteralExpression
      or NoneLiteralExpression => true,
    UnaryExpression { Operator: UnaryOperator.Negate, Operand: IntLiteralExpression or FloatLiteralExpression } => true,
    ParenthesizedExpression e => IsConstant(e.Inner),
    ListLiteralExpression e => e.Elements.All(IsConstant),
    MapLiteralExpression e => e.Entries.All(entry => IsConstant(entry.Key) && IsConstant(entry.Value)),
    TupleExpression e => e.Elements.All(IsConstant),
    CallExpression e when StructCreatedBy(e) is not null || CaseCreatedBy(e) is not null =>
      e.Arguments.All(a => IsConstant(a is NamedArgumentExpression named ? named.Value : a)),
    NameExpression e => IsFreeForType(e.Name) && FindCase(e.Name) is not null,
    FieldExpression e => CalleeName(e) is { } path && Lookup(path[..path.IndexOf('.')]) is null
                                                     && FindCase(path) is not null,
    _ => false,
  };

  // Whether working out a struct's field default needs that same default
  // again: its value makes structs, and each field such a struct leaves out
  // takes its default in turn. The struct that leads back, or null.
  private string? Loops(StructDeclaration owner, string field, HashSet<(StructDeclaration, string)> working)
  {
    if (owner.Fields.FirstOrDefault(f => f.Name == field)?.Default is not { } value)
    {
      return null;
    }

    if (!working.Add((owner, field)))
    {
      return owner.Name;
    }

    foreach (var call in Descendants(value).Prepend(value).OfType<CallExpression>())
    {
      if (StructCreatedBy(call) is not { } made)
      {
        continue;
      }

      var given = call.Arguments.OfType<NamedArgumentExpression>().Select(a => a.Name).ToHashSet();
      foreach (var left in made.Declaration.Fields.Where(f => f.Default is not null && !given.Contains(f.Name)))
      {
        if (Loops(made.Declaration, left.Name, working) is not null)
        {
          return made.Name;
        }
      }
    }

    working.Remove((owner, field));
    return null;
  }

  private static Variable StructVariable(StructDefinition structType) =>
    new(structType.Generic, false, SymbolKind.Struct, structType.Declaration.NameSpan);

  private static Variable FieldVariable(StructField field) =>
    new(field.Type, false, SymbolKind.Field, field.NameSpan);

  // The struct a call creates: `Point(…)` where Point is a struct and no
  // local or function of that name hides it.
  // A struct from a used module is created through its path, `common.Point(…)`.
  private StructDefinition? StructCreatedBy(CallExpression e) => e.Callee switch
  {
    NameExpression name when IsFreeForType(name.Name) => _structs.GetValueOrDefault(name.Name),
    FieldExpression field when CalleeName(field) is { } path && Lookup(path[..path.IndexOf('.')]) is null
      => _structs.GetValueOrDefault(path),
    _ => null,
  };

  // Whether a name is free for the program's own struct or case: no local or
  // global holds it, or only a prelude native does (`Set`), which a program's
  // declaration replaces, as its own function replaces a native.
  private bool IsFreeForType(string name) =>
    Lookup(name) is null or { Definition: null, Declarations: not null };

  private Span UseSpanOf(string name) => _useNames.TryGetValue(name, out var span) ? span : Span.Hidden;

  private TypeSymbol CheckStructCreation(CallExpression e, StructDefinition structType, TypeSymbol? expected = null)
  {
    if (e.Arguments.Any(a => a is SpreadExpression))
    {
      return CheckSpreadCreation(e, structType);
    }

    var bindings = new Dictionary<string, TypeSymbol>();
    var given = CheckFieldArguments(structType.Generic, e.Arguments, bindings, ExpectedArguments(structType, expected));

    // With positional arguments, which are already reported, the fields they
    // were meant for would only show up again as missing.
    var missing = structType.Fields.Where(f => !f.HasDefault && !given.Contains(f.Name)).Select(f => $"'{f.Name}'")
      .ToList();
    if (missing.Count > 0 && e.Arguments.All(a => a is NamedArgumentExpression))
    {
      var fields = missing.Count == 1 ? $"field {missing[0]}" : $"fields {string.Join(", ", missing[..^1])} and {missing[^1]}";
      _diagnostics.Report($"{structType.Name} is missing {fields}", e.Span,
        related: [new DiagnosticLabel(structType.Declaration.NameSpan, $"{structType.Name} is declared here")],
        fixes: [MissingNamesFix(e, [.. missing.Select(m => m.Trim('\''))], missing.Count == 1 ? "Add the missing field" : "Add the missing fields")]);
    }

    // Recorded with the type this creation gives it, so hover can show
    // `LogLine[int]` with its fields' types rather than the declaration's T.
    var created = new StructTypeSymbol(structType,
      [.. structType.TypeParameters.Select(p => bindings.GetValueOrDefault(p, TypeSymbol.Unknown))]);
    Record(e.Callee.Span, structType.Name,
      new Variable(created, false, SymbolKind.Struct, structType.Declaration.NameSpan));
    return created;
  }

  // The type arguments the type wanted where a struct is made gives it.
  private static Dictionary<string, TypeSymbol> ExpectedArguments(StructDefinition definition, TypeSymbol? expected)
  {
    var bindings = new Dictionary<string, TypeSymbol>();
    var inner = expected is OptionalTypeSymbol optional ? optional.Inner : expected;
    if (inner is StructTypeSymbol expectedStruct && ReferenceEquals(expectedStruct.Definition, definition))
    {
      foreach (var (parameter, argument) in definition.TypeParameters.Zip(expectedStruct.TypeArguments))
      {
        if (argument != TypeSymbol.Unknown)
        {
          bindings[parameter] = argument;
        }
      }
    }

    return bindings;
  }

  private int _spreadPlaces;

  // An empty span at a place no one wrote, for the parts of a spread's
  // rewrite: the editor leaves them out, and no two are the same.
  private Span Generated(Position at) => Span.Empty(at with { Derived = 1_000_000 + ++_spreadPlaces });

  // `ArticleView(..article without(md_content), author: a)`: each field of
  // the target that nothing names comes from the spread that has it. A
  // field a spread has but the target hasn't must be left out with
  // `without(…)`; one two spreads have is an error unless it is named or
  // left out of one; one of another type is an error at the spread. The
  // creation is then checked (and compiled) as the creation it stands for.
  private TypeSymbol CheckSpreadCreation(CallExpression e, StructDefinition target)
  {
    var named = e.Arguments.OfType<NamedArgumentExpression>().Select(a => a.Name).ToHashSet();
    var spreads = e.Arguments.OfType<SpreadExpression>().ToList();
    var sources = new List<StructTypeSymbol?>();
    foreach (var spread in spreads)
    {
      var type = TypeSymbol.Unknown;
      Speculate(() => type = CheckExpression(spread.Value));
      if (type is StructTypeSymbol structType)
      {
        sources.Add(structType);
        foreach (var left in spread.Without.Where(w => structType.Field(w.Text) is null))
        {
          _diagnostics.ReportNear($"{structType.Name} has no field '{left.Text}' to leave out", left.Span, left.Text,
            structType.Fields.Select(f => f.Name));
        }

        var extra = structType.Fields.Select(f => f.Name)
          .Where(f => target.Generic.Field(f) is null && spread.Without.All(w => w.Text != f)).ToList();
        if (extra.Count > 0)
        {
          var list = string.Join(", ", extra);
          var quoted = extra.Count == 1 ? $"'{extra[0]}'" : $"{string.Join(", ", extra[..^1].Select(f => $"'{f}'"))} and '{extra[^1]}'";
          var change = spread.Without.Count == 0
            ? new TextChange(Span.Empty(spread.Value.Span.End), $" without({list})")
            : new TextChange(Span.Empty(spread.Span.End with { Index = spread.Span.End.Index - 1, Column = spread.Span.End.Column - 1 }), $", {list}");
          _diagnostics.Report($"{target.Name} has no field for {quoted}", spread.Span,
            hint: $"leave {(extra.Count == 1 ? "it" : "them")} out with without({list})",
            fixes: [new DiagnosticFix($"Leave out {quoted}", [change])]);
        }
      }
      else
      {
        sources.Add(null);
        if (type != TypeSymbol.Unknown && type != TypeSymbol.Never)
        {
          _diagnostics.Report($"a spread takes a struct, found {type}", spread.Value.Span);
        }
      }
    }

    // the value each spread's fields are read from: itself when it is a
    // name or a path of fields, else a `then`'s name
    var reads = new List<Expression>();
    var thens = new List<(SpreadExpression Spread, string Name, Span Span)>();
    foreach (var spread in spreads)
    {
      if (Plain(spread.Value) is { } plain)
      {
        reads.Add(plain);
      }
      else
      {
        var name = $"_spread·{thens.Count + 1}";
        var span = Generated(spread.Span.Start);
        thens.Add((spread, name, span));
        reads.Add(new NameExpression(name, span));
      }
    }

    var arguments = new List<Expression>();
    var givenBy = new Dictionary<string, SpreadExpression>();
    foreach (var argument in e.Arguments)
    {
      if (argument is not SpreadExpression spread)
      {
        arguments.Add(argument);
        continue;
      }

      var index = spreads.IndexOf(spread);
      if (sources[index] is not { } source)
      {
        continue;
      }

      foreach (var field in target.Generic.Fields)
      {
        if (named.Contains(field.Name) || source.Field(field.Name) is not { } from
            || spread.Without.Any(w => w.Text == field.Name))
        {
          continue;
        }

        var at = Generated(spread.Span.End);
        if (givenBy.TryGetValue(field.Name, out var first))
        {
          _diagnostics.Report($"'{field.Name}' comes from more than one spread", spread.Span,
            hint: $"name it, or leave it out of one with without({field.Name})",
            related: [new DiagnosticLabel(first.Span, "it comes from here too")]);
          continue;
        }

        givenBy[field.Name] = spread;
        if (target.TypeParameters.Count == 0 && !TypeSymbol.IsAssignable(field.Type, from.Type))
        {
          _diagnostics.Report($"'{field.Name}' is {from.Type} in {source.Name}, but {field.Type} in {target.Name}",
            spread.Span);
          arguments.Add(new NamedArgumentExpression(field.Name, at, new ErrorExpression(at), at));
          continue;
        }

        arguments.Add(new NamedArgumentExpression(field.Name, at,
          new FieldExpression(reads[index], field.Name, at), at));
      }
    }

    Expression rewritten = e with { Arguments = arguments };
    foreach (var (spread, name, span) in Enumerable.Reverse(thens))
    {
      rewritten = new ThenExpression(spread.Value, name, span,
        new BlockExpression([new ExpressionStatement(rewritten, rewritten.Span)], rewritten.Span), e.Span);
    }

    // a plain value is read through copies; checked once as written, for
    // its hover and so it counts as used
    foreach (var spread in spreads.Where(s => Plain(s.Value) is not null))
    {
      CheckExpression(spread.Value);
    }

    SpreadRewrites.Set(e, rewritten);
    return CheckExpression(rewritten);
  }

  // A copy of a name or a path of fields, at places no one wrote; null for
  // anything else.
  private Expression? Plain(Expression value) => value switch
  {
    NameExpression name => new NameExpression(name.Name, Generated(name.Span.Start)),
    FieldExpression field when Plain(field.Target) is { } target => new FieldExpression(target, field.Name,
      Generated(field.Span.Start)),
    ParenthesizedExpression parenthesized => Plain(parenthesized.Inner),
    _ => null,
  };

  // `name: value` arguments for a struct's fields: each a field of it, once,
  // with a value of its type. Gives the names given. With bindings (when
  // creating a generic struct), the values decide its type parameters, and
  // are checked once all are known.
  private HashSet<string> CheckFieldArguments(StructTypeSymbol structType, IReadOnlyList<Expression> arguments,
    Dictionary<string, TypeSymbol>? bindings = null, Dictionary<string, TypeSymbol>? fromContext = null)
  {
    fromContext ??= [];
    var checks = new List<(TypeSymbol Declared, TypeSymbol Actual, Span Span)>();
    var given = new HashSet<string>();
    foreach (var argument in arguments)
    {
      if (argument is SpreadExpression)
      {
        // `with` takes named fields only; a spread says so itself
        CheckExpression(argument);
        continue;
      }

      if (argument is not NamedArgumentExpression named)
      {
        _diagnostics.Report($"write the field's name: {structType.Name}(field: value)", argument.Span);
        CheckExpression(argument);
        continue;
      }

      if (structType.Field(named.Name) is not { } field)
      {
        _diagnostics.ReportNear($"{structType.Name} has no field '{named.Name}'", named.NameSpan, named.Name,
          structType.Fields.Select(f => f.Name));
        CheckExpression(named.Value);
        continue;
      }

      if (!given.Add(named.Name))
      {
        _diagnostics.Report($"'{named.Name}' is given twice", named.NameSpan);
      }

      Record(named.NameSpan, named.Name, FieldVariable(field));
      var expected = bindings is null
        ? field.Type
        : TypeSymbol.Substitute(field.Type,
          bindings.Concat(fromContext.Where(b => !bindings.ContainsKey(b.Key))).ToDictionary());
      var actual = CheckExpression(named.Value, expected);
      if (bindings is not null)
      {
        Unify(field.Type, actual, bindings);
      }

      checks.Add((field.Type, actual, named.Value.Span));
    }

    // a type parameter the values leave open takes the type wanted where
    // the struct is made (`Store(inbox: sender)` returned as a Store[T])
    if (bindings is not null)
    {
      foreach (var (parameter, argument) in fromContext)
      {
        bindings.TryAdd(parameter, argument);
      }
    }

    foreach (var (declared, actual, span) in checks)
    {
      Expect(bindings is null ? declared : TypeSymbol.Substitute(declared, bindings), actual, span);
    }

    return given;
  }

  // `p.x`: the field's type; anything but a struct has no fields.
  private TypeSymbol CheckFieldAccess(FieldExpression e)
  {
    var targetType = CheckExpression(e.Target);
    var nameSpan = CalleeNameSpan(e) ?? e.Span;

    // `pair.0`: a tuple's item, by its place.
    if (e.Name.Length > 0 && char.IsAsciiDigit(e.Name[0]))
    {
      return TupleItem(e, targetType, nameSpan);
    }

    switch (targetType)
    {
      case StructTypeSymbol structType when structType.Field(e.Name) is { } field:
        Record(nameSpan, e.Name, FieldVariable(field));
        return field.Type;
      case StructTypeSymbol structType:
        if (e.Name != "")
        {
          _diagnostics.ReportNear($"{structType.Name} has no field '{e.Name}'", nameSpan, e.Name,
            structType.Fields.Select(f => f.Name));
        }

        return TypeSymbol.Unknown;
      case OptionalTypeSymbol { Inner: StructTypeSymbol optional }:
        _diagnostics.Report($"can't read '{e.Name}' of a {optional.Name}? that may be none", e.Target.Span,
          hint: "check it with 'if x != none' or use '?>>'");
        return TypeSymbol.Unknown;
      case var other when other != TypeSymbol.Unknown && other != TypeSymbol.Never && e.Name != "":
        _diagnostics.Report($"{other} has no fields", nameSpan);
        return TypeSymbol.Unknown;
      default:
        return TypeSymbol.Unknown;
    }
  }

  private TypeSymbol TupleItem(FieldExpression e, TypeSymbol targetType, Span nameSpan)
  {
    switch (targetType)
    {
      case TupleTypeSymbol tuple when int.TryParse(e.Name, out var index) && index < tuple.Elements.Count:
        return tuple.Elements[index];
      case TupleTypeSymbol tuple:
        _diagnostics.Report($"{tuple} has no item {e.Name}", nameSpan,
          hint: $"its items are {string.Join(", ", Enumerable.Range(0, tuple.Elements.Count).Select(i => $".{i}"))}");
        return TypeSymbol.Unknown;
      case OptionalTypeSymbol { Inner: TupleTypeSymbol optional }:
        _diagnostics.Report($"can't read item {e.Name} of a {optional}? that may be none", e.Target.Span,
          hint: "check it with 'if x != none' or use '?>>'");
        return TypeSymbol.Unknown;
      case var other when other != TypeSymbol.Unknown && other != TypeSymbol.Never:
        _diagnostics.Report($"{other} is not a tuple, so it has no item {e.Name}", nameSpan);
        return TypeSymbol.Unknown;
      default:
        return TypeSymbol.Unknown;
    }
  }

  private TypeSymbol CheckWith(WithExpression e)
  {
    var targetType = CheckExpression(e.Target);
    if (targetType is StructTypeSymbol structType)
    {
      CheckFieldArguments(structType, e.Arguments);
      return structType;
    }

    if (targetType != TypeSymbol.Unknown && targetType != TypeSymbol.Never)
    {
      _diagnostics.Report($"expected a struct, found {targetType}", e.Target.Span);
    }

    foreach (var argument in e.Arguments)
    {
      CheckExpression(argument is NamedArgumentExpression named ? named.Value : argument);
    }

    return targetType;
  }

  // `value => p.pos.x`: the field at the end of the path, through structs.
  private TypeSymbol? FieldPathType(TypeSymbol variableType, IReadOnlyList<(string Name, Span Span)> fields)
  {
    var type = variableType;
    foreach (var (name, span) in fields)
    {
      if (type is StructTypeSymbol structType && structType.Field(name) is { } field)
      {
        Record(span, name, FieldVariable(field));
        type = field.Type;
        continue;
      }

      if (type is StructTypeSymbol other)
      {
        _diagnostics.Report($"{other.Name} has no field '{name}'", span);
      }
      else if (type != TypeSymbol.Unknown)
      {
        _diagnostics.Report($"{type} has no fields", span);
      }

      return null;
    }

    return type;
  }
}
