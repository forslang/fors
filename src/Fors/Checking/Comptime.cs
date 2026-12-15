using System.Runtime.CompilerServices;
using Fors.Syntax;

namespace Fors.Checking;

// Values known while compiling: a type (a type parameter in a copy, or a
// struct named in an expression), a field of a struct, an attribute's value,
// lists of them, and the plain values a literal holds.
internal abstract record ComptimeValue;

internal sealed record TypeValue(TypeSymbol Type) : ComptimeValue;

internal sealed record FieldValue(string Name, TypeSymbol Type, IReadOnlyList<ComptimeStruct> Attributes)
  : ComptimeValue
{
  // Its default as written, for `std.reflect.default(field)`.
  public Expression? Default { get; init; }
}

// An attribute (or another struct value written as one), field by field.
internal sealed record ComptimeStruct(StructDefinition Definition, IReadOnlyDictionary<string, ComptimeValue> Fields)
  : ComptimeValue;

internal sealed record ComptimeList(IReadOnlyList<ComptimeValue> Items) : ComptimeValue;

// A map written with values known while compiling (an attribute's
// `headers: ["x-total": "how many"]`), its entries in the order written.
internal sealed record ComptimeMap(IReadOnlyList<(ComptimeValue Key, ComptimeValue Value)> Entries) : ComptimeValue;

// A case of an enum (`std.reflect.cases(T)`): its name and attributes, and
// the case and enum it is, to make one and to read its values.
internal sealed record CaseValue(string Name, IReadOnlyList<ComptimeStruct> Attributes, EnumCaseInfo Info,
  EnumTypeSymbol Enum) : ComptimeValue;

// A value a case holds (`std.reflect.values(c)`): its name (its place, as
// text, when the case's values have no names), type and place.
internal sealed record CaseFieldValue(string Name, TypeSymbol Type, int Index, EnumCaseInfo Case) : ComptimeValue;

// A function the code names (`list_users`, `common.handler`): its name, its
// attributes and its parameters; as a value in code, the name it was
// written as.
internal sealed record FunctionValue(
  string Name,
  Expression Reference,
  IReadOnlyList<ComptimeStruct> Attributes,
  IReadOnlyList<ParameterValue> Parameters) : ComptimeValue
{
  // What tells it apart from another function of its name (its
  // declaration), for copies made per comptime argument.
  public object? Key { get; init; }

  // What it gives (`std.reflect.returns(f)`).
  public TypeSymbol ReturnType { get; init; } = TypeSymbol.Unknown;
}

// A function's parameter (`std.reflect.parameters(f)`).
internal sealed record ParameterValue(string Name, TypeSymbol Type, IReadOnlyList<ComptimeStruct> Attributes)
  : ComptimeValue;

internal sealed record PlainValue(object? Value) : ComptimeValue;

// A case holding no values (`json.Snake`), given to an attribute's field.
internal sealed record CaseNameValue(EnumCaseInfo Info) : ComptimeValue;

// A trait named in code (`sluss.Problem`), for std.reflect.implements.
internal sealed record TraitValue(TraitDefinition Trait) : ComptimeValue;

// Names code made while compiling uses for a struct or an enum's case it
// can't name itself: a library's copy of a derive building the program's
// `User` (`User·4(…)`) or matching its cases. The name holds a `·`, which
// no program can write, and the checker and both compilers look it up here
// when their own names don't have it.
// A field's default as written names the structs and cases it makes as the
// struct's own file names them, while the code it goes into may be another
// module's (a derive's default body, or a struct made there, whose left-out
// fields take their defaults): those names become hidden ones, found by
// the type the default has.
internal static class HiddenDefaults
{
  public static Expression Rewrite(Expression written, TypeSymbol type, Func<object, string> hidden,
    Func<Span, Span> map, Func<Expression, Expression> other)
  {
    while (type is OptionalTypeSymbol optional)
    {
      type = optional.Inner;
    }

    var span = map(written.Span);
    switch (written, type)
    {
      case (ParenthesizedExpression parenthesized, _):
        return new ParenthesizedExpression(Rewrite(parenthesized.Inner, type, hidden, map, other), span);
      case (NameExpression or FieldExpression, EnumTypeSymbol enumType) when CaseNamed(enumType, written) is { } info:
        return new NameExpression(hidden(info), span);
      case (CallExpression { Callee: NameExpression or FieldExpression } call, StructTypeSymbol structType):
      {
        var fields = structType.Fields.ToDictionary(f => f.Name, f => f.Type);
        return new CallExpression(new NameExpression(hidden(structType.Definition), map(call.Callee.Span)),
          [.. call.Arguments.Select(a => Argument(a, n => fields.GetValueOrDefault(n), null))], span);
      }
      case (CallExpression { Callee: NameExpression or FieldExpression } call, EnumTypeSymbol enumType)
        when CaseNamed(enumType, call.Callee) is { } info:
      {
        var types = enumType.ValueTypes(info);
        var names = info.Declaration.ValueNames?.Select(v => v.Text).ToList();
        return new CallExpression(new NameExpression(hidden(info), map(call.Callee.Span)),
          [
            .. call.Arguments.Select((a, i) => Argument(a,
              n => names?.IndexOf(n) is >= 0 and var at ? types[at] : null,
              i < types.Count ? types[i] : null)),
          ], span);
      }
      case (ListLiteralExpression list, ListTypeSymbol listType):
        return new ListLiteralExpression([.. list.Elements.Select(e => Rewrite(e, listType.Element, hidden, map, other))],
          span);
      case (MapLiteralExpression mapLiteral, MapTypeSymbol mapType):
        return new MapLiteralExpression(
        [
          .. mapLiteral.Entries.Select(e => new MapEntry(Rewrite(e.Key, mapType.Key, hidden, map, other),
            Rewrite(e.Value, mapType.Value, hidden, map, other), map(e.Span))),
        ], span);
      case (TupleExpression tuple, TupleTypeSymbol tupleType) when tuple.Elements.Count == tupleType.Elements.Count:
        return new TupleExpression(
          [.. tuple.Elements.Select((e, i) => Rewrite(e, tupleType.Elements[i], hidden, map, other))], span);
      default:
        return other(written);
    }

    Expression Argument(Expression argument, Func<string, TypeSymbol?> named, TypeSymbol? positional) =>
      argument is NamedArgumentExpression n
        ? new NamedArgumentExpression(n.Name, map(n.NameSpan),
          named(n.Name) is { } fieldType ? Rewrite(n.Value, fieldType, hidden, map, other) : other(n.Value), map(n.Span))
        : positional is { } valueType ? Rewrite(argument, valueType, hidden, map, other) : other(argument);
  }

  // The enum's case a name or path names, by its last name.
  private static EnumCaseInfo? CaseNamed(EnumTypeSymbol type, Expression written) =>
    (written switch { NameExpression n => n.Name, FieldExpression f => f.Name, _ => null }) is { } name
      ? type.Definition.Cases.FirstOrDefault(c => c.Name == name)
      : null;
}

internal static class HiddenTypeNames
{
  private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, string> Names = new();
  private static readonly Dictionary<string, WeakReference<object>> Targets = [];
  private static int _next;

  // A StructDefinition's or an EnumCaseInfo's hidden name.
  public static string For(object target, string shown)
  {
    lock (Targets)
    {
      if (Names.TryGetValue(target, out var known))
      {
        return known;
      }

      var name = $"{shown}·t{++_next}";
      Names.Add(target, name);
      Targets[name] = new WeakReference<object>(target);
      return name;
    }
  }

  public static object? Find(string name)
  {
    if (!name.Contains('·'))
    {
      return null;
    }

    lock (Targets)
    {
      return Targets.TryGetValue(name, out var target) && target.TryGetTarget(out var found) ? found : null;
    }
  }

  // A struct given a hidden name, as code made elsewhere makes it: its
  // fields' defaults with their structs and cases named by hidden names.
  private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<StructDefinition, StructDeclaration>
    Declarations = new();

  public static bool HasDeclaration(StructDefinition definition)
  {
    lock (Targets)
    {
      return Declarations.TryGetValue(definition, out _);
    }
  }

  public static void SetDeclaration(StructDefinition definition, StructDeclaration declaration)
  {
    lock (Targets)
    {
      Declarations.AddOrUpdate(definition, declaration);
    }
  }

  public static StructDeclaration DeclarationOf(StructDefinition definition)
  {
    lock (Targets)
    {
      return Declarations.TryGetValue(definition, out var declaration) ? declaration : definition.Declaration;
    }
  }

  public static List<(string Name, object Target)> All()
  {
    lock (Targets)
    {
      var all = new List<(string, object)>();
      foreach (var (name, target) in Targets)
      {
        if (target.TryGetTarget(out var found))
        {
          all.Add((name, found));
        }
      }

      return all;
    }
  }
}

// A function that reads its type parameter as a value (`std.reflect.fields(T)`)
// is copied for each type it is called with: the copy's loops over values
// known while compiling are unrolled, its `if`s on them pruned, and its
// reflection turned into what it describes (`field.name` the field's name,
// `value >> std.reflect.get(field)` the field read). The copy is then an
// ordinary function. Every node of it is new, its spans marked with an
// ordinal of its own (Position.Derived), and each unrolled round gets
// another, so nothing kept per node or per span is shared between copies
// or rounds.
// What the expander asks the checker making the copy.
internal interface IComptimeHost
{
  string? ReflectMember(Expression callee);

  // The trait a name or path names, or null.
  TraitDefinition? TraitNamed(Expression expression);

  // Whether the type has the trait: derived, implemented (a conditional
  // impl included), or one the language gives it (Ordered, Number).
  bool Implements(TypeSymbol type, TraitDefinition trait);

  // The std.strings function a callee names, or null.
  string? StringsMember(Expression callee);

  // The std.lists function a callee names, or null.
  string? ListsMember(Expression callee);

  TypeSymbol? TypeNamed(Expression expression);

  IReadOnlyList<FieldValue>? FieldsOf(TypeSymbol type);

  IReadOnlyList<ComptimeStruct> AttributesOf(TypeSymbol type);

  IReadOnlyList<CaseValue>? CasesOf(TypeSymbol type);

  FunctionValue? FunctionNamed(Expression expression);

  // Whether the function a call goes to takes a type at that argument
  // (`comptime t: type`).
  bool TakesAType(Expression callee, int index);

  // A hidden name for a struct (StructDefinition) or a case (EnumCaseInfo),
  // known to this checker from now on.
  string HiddenName(object target);

  // A number for code worked out from the code at a place (a copy's, a
  // loop round's), which its spans carry (Position.Derived) so they differ
  // from the written ones and each other's. Counted by the checker, so the
  // same program always gets the same numbers: they reach the names of the
  // functions compiled from that code, which a build's cached parts are
  // found by.
  int NextOrdinal();

  // An attribute's struct made in code (`Key()`), field by field.
  ComptimeStruct? StructValue(StructTypeSymbol type, IReadOnlyList<Expression> arguments);
}

internal sealed class ComptimeExpander(IComptimeHost host, List<Diagnostic> diagnostics)
{
  // This expansion's number, taken when first needed (an expander that
  // only evaluates takes none).
  private int? _ordinal;

  private int Ordinal
  {
    get => _ordinal ??= host.NextOrdinal();
    set => _ordinal = value;
  }

  private readonly List<Dictionary<string, ComptimeValue?>> _scopes = [];

  // How many real loops deep the expansion is inside an unrolled loop's
  // round (-1 outside one), and whether a round leaves its loop with
  // break or continue, which makes the unrolled loop a real one.
  private int _loopsInRound = -1;

  private bool _roundJumps;

  private bool _inFunction;

  public FunctionDeclaration Expand(FunctionDeclaration function, IReadOnlyDictionary<string, TypeSymbol> types,
    string name, IReadOnlyDictionary<string, ComptimeValue>? values = null)
  {
    _inFunction = true;
    _scopes.Add(types.ToDictionary(t => t.Key, ComptimeValue? (t) => new TypeValue(t.Value)));
    foreach (var parameter in function.Parameters)
    {
      if (values?.GetValueOrDefault(parameter.Name) is { } value)
      {
        // a function given to a comptime parameter is still called through
        // the parameter, which the call passes it to, so a copy made in
        // another module needn't name it
        _scopes[^1][parameter.Name] = value is FunctionValue f
          ? f with { Reference = new NameExpression(parameter.Name, f.Reference.Span) }
          : value;
      }
      else
      {
        Shadow(parameter.Name);
      }
    }

    return function with
    {
      Name = name,
      NameSpan = Map(function.NameSpan),
      Parameters = [.. function.Parameters.Where(p => values?.GetValueOrDefault(p.Name) is not TypeValue).Select(Parameter)],
      Body = Block(function.Body),
      Span = Map(function.Span),
    };
  }

  // A function that isn't generic, worked out once in its own place: its
  // name and spans stay, so it is still the function every use finds.
  public FunctionDeclaration ExpandInPlace(FunctionDeclaration function) =>
    Expand(function, new Dictionary<string, TypeSymbol>(), function.Name) with
    {
      NameSpan = function.NameSpan, Span = function.Span,
    };

  // A file's top-level code that reads something while compiling
  // (`std.reflect.fields(Point) >> for field { … }`), worked out in its own
  // place: its spans stay the written ones (only an unrolled loop's rounds
  // get places of their own), so the editor still sees the code as written.
  public List<Statement> ExpandTopLevel(IReadOnlyList<Statement> statements)
  {
    Ordinal = 0;
    return Scoped(() =>
    {
      var expanded = new List<Statement>();
      foreach (var statement in statements)
      {
        expanded.AddRange(Statement(statement));
      }

      return expanded;
    });
  }

  private Span Map(Span span) =>
    new(span.Start with { Derived = Ordinal }, span.End with { Derived = Ordinal });

  private ParameterDeclaration Parameter(ParameterDeclaration parameter) =>
    parameter with { Span = Map(parameter.Span), Type = Type(parameter.Type) };

  private TypeNode Type(TypeNode type) => type switch
  {
    NamedType t => t with { Span = Map(t.Span), Arguments = t.Arguments?.Select(Type).ToList() },
    ListType t => t with { Element = Type(t.Element), Span = Map(t.Span) },
    MapType t => t with { Key = Type(t.Key), Value = Type(t.Value), Span = Map(t.Span) },
    FunctionType t => t with
    {
      Parameters = [.. t.Parameters.Select(Type)],
      ReturnType = t.ReturnType is null ? null : Type(t.ReturnType),
      Span = Map(t.Span),
    },
    OptionalType t => t with { Inner = Type(t.Inner), Span = Map(t.Span) },
    TupleType t => t with { Elements = [.. t.Elements.Select(Type)], Span = Map(t.Span) },
    InferredType t => t with { Span = Map(t.Span) },
    ErrorType t => t with { Span = Map(t.Span) },
    _ => type,
  };

  // A name the code binds here (a local, a parameter), hiding anything
  // outside of that name.
  private bool Bound(string name)
  {
    for (var i = _scopes.Count - 1; i >= 0; i--)
    {
      if (_scopes[i].TryGetValue(name, out var value))
      {
        return value is null;
      }
    }

    return false;
  }

  private static bool IsPlainList(ComptimeValue? value) =>
    value is ComptimeList list && list.Items.All(i => i is PlainValue || IsPlainList(i));

  // A name bound to a value known while compiling whose type is written,
  // kept as a typed bind too (see Statement).
  private static string TypedKey(string name) => "\u0001typed " + name;

  private bool IsTyped(string name)
  {
    for (var i = _scopes.Count - 1; i >= 0; i--)
    {
      if (_scopes[i].ContainsKey(name))
      {
        return _scopes[i].ContainsKey(TypedKey(name)) && _scopes[i][name] is not null;
      }
    }

    return false;
  }

  private ComptimeValue? Lookup(string name)
  {
    for (var i = _scopes.Count - 1; i >= 0; i--)
    {
      if (_scopes[i].TryGetValue(name, out var value))
      {
        return value;
      }
    }

    return null;
  }

  // What the expression is while compiling, or null when it is only known
  // when the program runs.
  private ComptimeValue? Evaluate(Expression expression)
  {
    switch (expression)
    {
      case IntLiteralExpression e:
        return new PlainValue(e.Value);
      case FloatLiteralExpression e:
        return new PlainValue(e.Value);
      case StringLiteralExpression e:
        return new PlainValue(e.Value);
      case BoolLiteralExpression e:
        return new PlainValue(e.Value);
      case NoneLiteralExpression:
        return new PlainValue(null);
      case UnaryExpression { Operator: UnaryOperator.Negate } e when Evaluate(e.Operand) is PlainValue { Value: long n }:
        return new PlainValue(-n);
      case UnaryExpression { Operator: UnaryOperator.Negate } e when Evaluate(e.Operand) is PlainValue { Value: double d }:
        return new PlainValue(-d);
      case UnaryExpression { Operator: UnaryOperator.Not } e when Evaluate(e.Operand) is PlainValue { Value: bool b }:
        return new PlainValue(!b);
      case ParenthesizedExpression e:
        return Evaluate(e.Inner);
      case NameExpression e when Lookup(e.Name) is { } value:
        return value;
      case NameExpression or FieldExpression when host.TypeNamed(expression) is { } type:
        return new TypeValue(type);
      case NameExpression e when Bound(e.Name):
        return null;
      case NameExpression or FieldExpression when host.TraitNamed(expression) is { } trait:
        return new TraitValue(trait);
      case NameExpression or FieldExpression when host.FunctionNamed(expression) is { } function:
        return function;
      case FieldExpression e when Evaluate(e.Target) is { } target:
        return Member(target, e.Name);
      case ListLiteralExpression e:
      {
        var items = e.Elements.Select(Evaluate).ToList();
        return items.All(i => i is not null) ? new ComptimeList(items!) : null;
      }
      case MapLiteralExpression e:
      {
        var entries = e.Entries.Select(entry => (Key: Evaluate(entry.Key), Value: Evaluate(entry.Value))).ToList();
        return entries.All(entry => entry.Key is not null && entry.Value is not null)
          ? new ComptimeMap([.. entries.Select(entry => (entry.Key!, entry.Value!))])
          : null;
      }
      // `std.reflect.attribute(field, Key) ?? Key()`: the attribute, or the
      // struct's defaults
      case BinaryExpression { Operator: BinaryOperator.Fallback } e when Evaluate(e.Left) is { } left:
        return left is PlainValue { Value: null }
          ? e.Right is CallExpression made && host.TypeNamed(made.Callee) is StructTypeSymbol attribute
            ? host.StructValue(attribute, made.Arguments)
            : Evaluate(e.Right)
          : left;
      case BinaryExpression e:
        return Binary(e);
      case CallExpression e when host.ReflectMember(e.Callee) is { } member:
        return Reflect(member, e);
      // an `if` whose condition is known: the value of the branch it takes
      // (none for a missing else), when that is one expression
      case IfExpression { Bind: null } e when Evaluate(e.Condition) is PlainValue { Value: bool taken }:
        return taken ? Last(e.Then) : e.Else is null ? new PlainValue(null) : e.Else is BlockExpression elseBlock ? Last(elseBlock) : Evaluate(e.Else);
      // std.lists' `first` of a known list
      case CallExpression { Arguments: [var firstOf] } e when host.ListsMember(e.Callee) == "first"
                                                              && Evaluate(firstOf) is ComptimeList items:
        return items.Items.Count > 0 ? items.Items[0] : new PlainValue(null);
      // std.lists' `flatten` of a known list of known lists
      case CallExpression { Arguments: [var nested] } e when host.ListsMember(e.Callee) == "flatten"
                                                              && Evaluate(nested) is ComptimeList outer
                                                              && outer.Items.All(i => i is ComptimeList):
        return new ComptimeList([.. outer.Items.SelectMany(i => ((ComptimeList)i).Items)]);
      // the prelude's `last` of a known list
      case CallExpression { Callee: NameExpression { Name: "last" }, Arguments: [var lastOf] }
        when !Bound("last") && Evaluate(lastOf) is ComptimeList items:
        return items.Items.Count > 0 ? items.Items[^1] : new PlainValue(null);
      // the prelude's `get` of a known list at a known place
      case CallExpression { Callee: NameExpression { Name: "get" }, Arguments: [var listed, var index] }
        when !Bound("get") && Evaluate(listed) is ComptimeList items && Evaluate(index) is PlainValue { Value: long at }:
        return at >= 0 && at < items.Items.Count ? items.Items[(int)at] : new PlainValue(null);
      // std.strings on known text
      case CallExpression e when host.StringsMember(e.Callee) is { } member
                                  && e.Arguments.Select(Evaluate).ToList() is var known
                                  && known.All(k => k is PlainValue { Value: string }):
      {
        var texts = known.Select(k => (string)((PlainValue)k!).Value!).ToList();
        return (member, texts) switch
        {
          ("contains", [var text, var part]) => new PlainValue(text.Contains(part, StringComparison.Ordinal)),
          ("starts_with", [var text, var start]) => new PlainValue(text.StartsWith(start, StringComparison.Ordinal)),
          ("ends_with", [var text, var end]) => new PlainValue(text.EndsWith(end, StringComparison.Ordinal)),
          ("replace", [var text, var old, var with]) when old != "" => new PlainValue(text.Replace(old, with, StringComparison.Ordinal)),
          ("split", [var text, var separator]) when separator != "" =>
            new ComptimeList([.. text.Split(separator).Select(t => (ComptimeValue)new PlainValue(t))]),
          ("trim", [var text]) => new PlainValue(text.Trim()),
          ("lower", [var text]) => new PlainValue(text.ToLowerInvariant()),
          ("upper", [var text]) => new PlainValue(text.ToUpperInvariant()),
          _ => null,
        };
      }
      // text whose parts are all known
      case InterpolatedStringExpression e
        when e.Parts.Select(Evaluate).ToList() is var parts && parts.All(p => p is PlainValue):
        return new PlainValue(string.Concat(parts.Select(p => Shown(((PlainValue)p!).Value))));
      // a `for` over a known list whose body gives a known value each round
      // (`reflect.parameters(f) >> for p { p.name }`)
      case ForExpression { Pattern: null, Body.Statements: [ExpressionStatement { Expression: var each }] } e
        when Evaluate(e.Iterable) is ComptimeList list:
      {
        var items = new List<ComptimeValue>();
        foreach (var item in list.Items)
        {
          _scopes.Add(new Dictionary<string, ComptimeValue?> { [e.Variable] = item });
          var value = Evaluate(each);
          _scopes.RemoveAt(_scopes.Count - 1);
          // only plain values (names, numbers) and lists of them: anything
          // else is left to the unrolled loop, which says what can't be code
          if (value is null || (value is not (PlainValue or FieldValue or ParameterValue) && !IsPlainList(value)))
          {
            return null;
          }

          if (value is not PlainValue { Value: null })
          {
            items.Add(value);
          }
        }

        return new ComptimeList(items);
      }
      // the prelude's `has` on a known list
      case CallExpression { Callee: NameExpression { Name: "has" }, Arguments: [var container, var wanted] }
        when !Bound("has") && Evaluate(container) is ComptimeList list && Evaluate(wanted) is PlainValue item:
        return new PlainValue(list.Items.Any(i => i is PlainValue p && Equals(p.Value, item.Value)));
      // the prelude's `length` of a list or text known while compiling
      case CallExpression { Callee: NameExpression { Name: "length" }, Arguments: [var counted] }
        when !Bound("length") && Evaluate(counted) is { } value:
        return value switch
        {
          ComptimeList list => new PlainValue((long)list.Items.Count),
          PlainValue { Value: string text } => new PlainValue((long)text.EnumerateRunes().Count()),
          _ => null,
        };
      default:
        return null;
    }
  }

  // A block's value while compiling, when it is one expression (none when
  // it is empty).
  private ComptimeValue? Last(BlockExpression block) => block.Statements switch
  {
    [] => new PlainValue(null),
    [ExpressionStatement { Expression: var only }] => Evaluate(only),
    _ => null,
  };

  // A plain value as interpolation shows it.
  private static string Shown(object? value) => value switch
  {
    null => "none",
    bool b => b ? "true" : "false",
    double d => Floats.Format(d),
    long n => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
    _ => value.ToString() ?? "",
  };

  private static ComptimeValue? Member(ComptimeValue target, string name) => (target, name) switch
  {
    (FieldValue field, "name") => new PlainValue(field.Name),
    (FieldValue field, "type") => new TypeValue(field.Type),
    (CaseValue value, "name") => new PlainValue(value.Name),
    (CaseFieldValue value, "name") => new PlainValue(value.Name),
    (CaseFieldValue value, "type") => new TypeValue(value.Type),
    (CaseFieldValue value, "index") => new PlainValue((long)value.Index),
    (FunctionValue function, "name") => new PlainValue(function.Name),
    (ParameterValue parameter, "name") => new PlainValue(parameter.Name),
    (ParameterValue parameter, "type") => new TypeValue(parameter.Type),
    (ComptimeStruct value, _) => value.Fields.GetValueOrDefault(name),
    _ => null,
  };

  private ComptimeValue? Binary(BinaryExpression e)
  {
    // two lists known while compiling, joined
    if (e.Operator == BinaryOperator.Concat && Evaluate(e.Left) is ComptimeList first
                                              && Evaluate(e.Right) is ComptimeList second)
    {
      return new ComptimeList([.. first.Items, .. second.Items]);
    }

    if (Evaluate(e.Left) is not PlainValue left)
    {
      return null;
    }

    // && and || stop where the left side decides
    switch (e.Operator, left.Value)
    {
      case (BinaryOperator.And, false):
        return new PlainValue(false);
      case (BinaryOperator.Or, true):
        return new PlainValue(true);
    }

    if (Evaluate(e.Right) is not PlainValue right)
    {
      return null;
    }

    return (e.Operator, left.Value, right.Value) switch
    {
      (BinaryOperator.And or BinaryOperator.Or, bool, bool b) => new PlainValue(b),
      (BinaryOperator.Equal, var a, var b) => new PlainValue(Equals(a, b)),
      (BinaryOperator.NotEqual, var a, var b) => new PlainValue(!Equals(a, b)),
      (BinaryOperator.Concat, string a, string b) => new PlainValue(a + b),
      (BinaryOperator.Less, long a, long b) => new PlainValue(a < b),
      (BinaryOperator.Greater, long a, long b) => new PlainValue(a > b),
      (BinaryOperator.LessEqual, long a, long b) => new PlainValue(a <= b),
      (BinaryOperator.GreaterEqual, long a, long b) => new PlainValue(a >= b),
      (BinaryOperator.Add, long a, long b) => new PlainValue(a + b),
      (BinaryOperator.Subtract, long a, long b) => new PlainValue(a - b),
      _ => null,
    };
  }

  // std.reflect's functions, on values known while compiling.
  private ComptimeValue? Reflect(string member, CallExpression e)
  {
    var arguments = e.Arguments.Select(Evaluate).ToList();
    switch (member, arguments)
    {
      case ("arguments", [TypeValue { Type: var type }]):
        return new ComptimeList(type switch
        {
          StructTypeSymbol t => [.. t.TypeArguments.Select(a => (ComptimeValue)new TypeValue(a))],
          EnumTypeSymbol t => [.. t.TypeArguments.Select(a => (ComptimeValue)new TypeValue(a))],
          ListTypeSymbol t => [new TypeValue(t.Element)],
          OptionalTypeSymbol t => [new TypeValue(t.Inner)],
          SetTypeSymbol t => [new TypeValue(t.Element)],
          MapTypeSymbol t => [new TypeValue(t.Key), new TypeValue(t.Value)],
          _ => [],
        });
      case ("implements", [TypeValue { Type: var type }, TraitValue { Trait: var trait }]):
        return new PlainValue(host.Implements(type, trait));
      case ("implements", _):
        diagnostics.Add(new Diagnostic("std.reflect.implements takes a type and a trait", e.Span));
        return new PlainValue(false);
      case ("returns", [FunctionValue function]):
        return new TypeValue(function.ReturnType);
      case ("fields", [TypeValue { Type: var type }]):
        if (host.FieldsOf(type) is { } fields)
        {
          return new ComptimeList(fields);
        }

        diagnostics.Add(new Diagnostic($"std.reflect.fields takes a struct, found {type}", e.Span));
        return new ComptimeList([]);
      // a struct or enum as declared, as its values print: a derive for a
      // generic type is written once, for Page[T]
      case ("name", [TypeValue { Type: StructTypeSymbol type }]):
        return new PlainValue(type.Definition.Name);
      case ("name", [TypeValue { Type: EnumTypeSymbol type }]):
        return new PlainValue(type.Definition.Name);
      case ("name", [TypeValue { Type: var type }]):
        return new PlainValue(type.ToString());
      case ("cases", [TypeValue { Type: var type }]):
        if (host.CasesOf(type) is { } cases)
        {
          return new ComptimeList(cases);
        }

        diagnostics.Add(new Diagnostic($"std.reflect.cases takes an enum, found {type}", e.Span));
        return new ComptimeList([]);
      case ("parameters", [FunctionValue function]):
        return new ComptimeList(function.Parameters);
      case ("kind", [TypeValue { Type: var type }]):
        return new PlainValue(type switch { StructTypeSymbol => "struct", EnumTypeSymbol => "enum", _ => "other" });
      case ("is_plain", [TypeValue { Type: var type }]):
        return new PlainValue(type is EnumTypeSymbol plain && plain.Definition.Cases.All(c => c.Types.Count == 0));
      case ("is_optional", [TypeValue { Type: var type }]):
        return new PlainValue(type is OptionalTypeSymbol);
      case ("has_default", [FieldValue field]):
        return new PlainValue(field.Default is not null);
      case ("values", [CaseValue value]):
      {
        var types = value.Enum.ValueTypes(value.Info);
        var names = value.Info.Declaration.ValueNames;
        return new ComptimeList([
          .. types.Select((type, i) => new CaseFieldValue(names is null ? $"{i}" : names[i].Text, type, i, value.Info)),
        ]);
      }
      case ("named", [CaseValue value]):
        return new PlainValue(value.Info.Declaration.ValueNames is not null);
      case ("count", [CaseValue value]):
        return new PlainValue((long)value.Info.Types.Count);
      case ("default" or "make" or "each_case" or "call" or "compile_error", _):
        // code, not a value: see Expression
        return null;
      case ("name", [FieldValue field]):
        return new PlainValue(field.Name);
      case ("name", [CaseValue value]):
        return new PlainValue(value.Name);
      case ("name", [FunctionValue function]):
        return new PlainValue(function.Name);
      case ("name", [ParameterValue parameter]):
        return new PlainValue(parameter.Name);
      // a field's, case's, function's or parameter's attributes
      case ("has", [{ } owner, TypeValue { Type: StructTypeSymbol attribute }]) when AttributesOn(owner) is { } list:
        return new PlainValue(list.Any(a => a.Definition == attribute.Definition));
      case ("attribute", [{ } owner, TypeValue { Type: StructTypeSymbol attribute }]) when AttributesOn(owner) is { } list:
        return list.FirstOrDefault(a => a.Definition == attribute.Definition) ?? (ComptimeValue)new PlainValue(null);
      // a struct's or enum's own attributes: `@Table(name: "users") struct User`
      case ("has", [TypeValue { Type: var type }, TypeValue { Type: StructTypeSymbol attribute }]):
        return new PlainValue(host.AttributesOf(type).Any(a => a.Definition == attribute.Definition));
      case ("attribute", [TypeValue { Type: var type }, TypeValue { Type: StructTypeSymbol attribute }]):
        return host.AttributesOf(type).FirstOrDefault(a => a.Definition == attribute.Definition)
               ?? (ComptimeValue)new PlainValue(null);
      case ("get", _):
        // the field read, not a value: see Expression
        return null;
      default:
        diagnostics.Add(new Diagnostic(
          $"std.reflect.{member} needs values known while compiling here", e.Span,
          Hint: "give it a type, a function's name, something from std.reflect.fields, cases or parameters, or an attribute's struct"));
        return new PlainValue(null);
    }
  }

  // `std.reflect.make(T, fn(field) { … })`, `std.reflect.make(c, fn(v) { … })`
  // and `value >> std.reflect.each_case(T, fn(c) { … })` as code, and the
  // values read in an each_case's arm.
  private readonly Dictionary<(EnumCaseInfo Case, int Index), string> _caseBindings = [];

  // `std.reflect.compile_error("…")` calls the expansion kept: each makes
  // the copy an error, reported where the copy was asked for.
  public List<Diagnostic> Raised { get; } = [];

  private Expression? Code(string member, CallExpression e)
  {
    var span = Map(e.Span);
    switch (member, e.Arguments)
    {
      case ("compile_error", [var argument]):
        if (Evaluate(argument) is PlainValue { Value: string message })
        {
          Raised.Add(new Diagnostic(message, e.Span));
        }
        else
        {
          diagnostics.Add(new Diagnostic("std.reflect.compile_error needs text known while compiling", argument.Span));
        }

        return new ErrorExpression(span);
      case ("default", [var argument]):
        if (Evaluate(argument) is FieldValue { Default: { } written } withDefault)
        {
          return Default(written, withDefault.Type);
        }

        diagnostics.Add(new Diagnostic("std.reflect.default needs a field from std.reflect.fields that has a default",
          argument.Span));
        return new ErrorExpression(span);
      case ("make", [var target, LambdaExpression { Parameters: [var parameter] } each]):
        switch (Evaluate(target))
        {
          case TypeValue { Type: StructTypeSymbol type } when host.FieldsOf(type) is { } fields:
            return Made(new NameExpression(host.HiddenName(type.Definition), span),
              [.. fields.Select(f => (f.Name, f.Type, (ComptimeValue)f))], each, parameter.Name, named: true, span);
          case CaseValue made:
          {
            var callee = new NameExpression(host.HiddenName(made.Info), span);
            if (made.Info.Types.Count == 0)
            {
              return callee;
            }

            var values = (ComptimeList)Reflect("values", new CallExpression(e.Callee, [target], e.Span))!;
            return Made(callee, [.. values.Items.Cast<CaseFieldValue>().Select(v => (v.Name, v.Type, (ComptimeValue)v))],
              each, parameter.Name, named: made.Info.Declaration.ValueNames is not null, span);
          }
          case var other:
            diagnostics.Add(new Diagnostic(
              "std.reflect.make takes a struct's type or a case from std.reflect.cases"
              + (other is TypeValue { Type: var found } ? $", found {found}" : ""), target.Span,
              Hint: "check what it is first: if std.reflect.kind(T) == \"struct\" { … }"));
            return new ErrorExpression(span);
        }
      // the function called with the body written out for each of its
      // parameters, as make does for a struct's fields
      case ("call", [var target, LambdaExpression { Parameters: [var parameter] } each]):
        if (Evaluate(target) is FunctionValue function && Literal(function, span) is { } called)
        {
          return Made(called, [.. function.Parameters.Select(p => (p.Name, p.Type, (ComptimeValue)p))], each,
            parameter.Name, named: false, span);
        }

        diagnostics.Add(new Diagnostic("std.reflect.call takes a function known while compiling", target.Span,
          Hint: "a function's name, or a comptime parameter given one"));
        return new ErrorExpression(span);
      case ("each_case", [var matched, var type, LambdaExpression { Parameters: [var parameter] } each]):
      {
        if (Evaluate(type) is not TypeValue { Type: EnumTypeSymbol enumType } || host.CasesOf(enumType) is not { } cases)
        {
          diagnostics.Add(new Diagnostic("std.reflect.each_case takes an enum's type", type.Span));
          return new ErrorExpression(span);
        }

        var arms = new List<MatchArm>();
        foreach (var @case in cases)
        {
          var hidden = host.HiddenName(@case.Info);
          var types = enumType.ValueTypes(@case.Info);
          var names = @case.Info.Declaration.ValueNames;
          var bindings = types.Select((_, i) => $"_case·{Ordinal}·{@case.Info.Index}·{i}").ToList();
          // each arm and name with spans of its own: what is kept per span
          // (a name's declared type) mustn't be shared between them
          Span Fresh()
          {
            var ordinal = host.NextOrdinal();
            return new Span(e.Span.Start with { Derived = ordinal }, e.Span.End with { Derived = ordinal });
          }

          var armSpan = Fresh();
          var pattern = new CasePattern(hidden, armSpan, types.Count == 0 ? null
            : names is null
              ? [.. bindings.Select(b => (Pattern)new BindingPattern(b, Fresh()))]
              : [.. bindings.Select((b, i) => (Pattern)new NamedPattern(names[i].Text, armSpan, new BindingPattern(b, Fresh()), armSpan))],
            armSpan);
          for (var i = 0; i < bindings.Count; i++)
          {
            _caseBindings[(@case.Info, i)] = bindings[i];
          }

          arms.Add(new MatchArm(pattern, Inline(each, parameter.Name, @case), armSpan));
        }

        return new MatchExpression(Expression(matched), span, arms, span);
      }
      default:
        return null;
    }
  }

  // A struct or case made of the function's body written out for each of
  // its fields or values, each bound to a local first (with its type), so
  // a `?` leaving partway through leaves nothing half made.
  private BlockExpression Made(Expression callee, IReadOnlyList<(string Name, TypeSymbol Type, ComptimeValue Item)> parts,
    LambdaExpression each, string parameter, bool named, Span span)
  {
    var statements = new List<Statement>();
    var arguments = new List<Expression>();
    foreach (var (name, type, item) in parts)
    {
      var local = $"_made·{host.NextOrdinal()}";
      var at = Fresh(span);
      statements.Add(new BindStatement(Inline(each, parameter, item), local, at, false, at, TypeNodeOf(type, at)));
      var read = new NameExpression(local, at);
      arguments.Add(named ? new NamedArgumentExpression(name, span, read, span) : read);
    }

    statements.Add(new ExpressionStatement(new CallExpression(callee, arguments, span), span));
    return new BlockExpression(statements, span);
  }

  private Span Fresh(Span span)
  {
    var ordinal = host.NextOrdinal();
    return new Span(span.Start with { Derived = ordinal }, span.End with { Derived = ordinal });
  }

  // A type written out, the program's structs and enums by hidden names;
  // null for one that can't be (it is then inferred).
  private TypeNode? TypeNodeOf(TypeSymbol type, Span at)
  {
    TypeNode? Of(TypeSymbol t) => TypeNodeOf(t, at);
    switch (type)
    {
      case PrimitiveTypeSymbol primitive when primitive != TypeSymbol.Unknown && primitive != TypeSymbol.Never:
        return new NamedType(primitive.Name, at);
      // a conditional impl's type parameter, in a default copied for it
      case TypeParameterSymbol t:
        return new NamedType(t.Name, at);
      case ListTypeSymbol t:
        return Of(t.Element) is { } element ? new ListType(element, at) : null;
      case SetTypeSymbol t:
        return Of(t.Element) is { } item ? new NamedType("Set", at, [item]) : null;
      case MapTypeSymbol t:
        return Of(t.Key) is { } key && Of(t.Value) is { } value ? new MapType(key, value, at) : null;
      case OptionalTypeSymbol t:
        return Of(t.Inner) is { } inner ? new OptionalType(inner, at) : null;
      case TupleTypeSymbol t:
      {
        var elements = t.Elements.Select(Of).ToList();
        return elements.All(e => e is not null) ? new TupleType(elements!, at) : null;
      }
      case FunctionTypeSymbol t:
      {
        var parameters = t.Parameters.Select(Of).ToList();
        return parameters.All(p => p is not null) && Of(t.ReturnType) is { } returns
          ? new FunctionType(parameters!, returns, at)
          : null;
      }
      case StructTypeSymbol t:
      {
        var arguments = t.TypeArguments.Select(Of).ToList();
        return arguments.All(a => a is not null)
          ? new NamedType(host.HiddenName(t.Definition), at, arguments.Count == 0 ? null : [.. arguments.OfType<TypeNode>()])
          : null;
      }
      case EnumTypeSymbol t:
      {
        var arguments = t.TypeArguments.Select(Of).ToList();
        return arguments.All(a => a is not null)
          ? new NamedType(host.HiddenName(t.Definition), at, arguments.Count == 0 ? null : [.. arguments.OfType<TypeNode>()])
          : null;
      }
      default:
        return null;
    }
  }

  // A function's body written out for one value known while compiling, as
  // a block with its parameter bound to it, with spans of its own.
  private BlockExpression Inline(LambdaExpression each, string parameter, ComptimeValue item)
  {
    var outer = Ordinal;
    Ordinal = host.NextOrdinal();
    try
    {
      return Scoped(() =>
      {
        _scopes[^1][parameter] = item;
        return Block(each.Body);
      });
    }
    finally
    {
      Ordinal = outer;
    }
  }

  private static IReadOnlyList<ComptimeStruct>? AttributesOn(ComptimeValue owner) => owner switch
  {
    FieldValue field => field.Attributes,
    CaseValue value => value.Attributes,
    FunctionValue function => function.Attributes,
    ParameterValue parameter => parameter.Attributes,
    _ => null,
  };

  // A name or path again, with this copy's spans.
  private Expression Rewritten(Expression reference) => reference switch
  {
    NameExpression e => e with { Span = Map(e.Span) },
    FieldExpression e => e with { Target = Rewritten(e.Target), Span = Map(e.Span) },
    _ => reference,
  };

  // A function a copy writes back where it was known while compiling, so a
  // call in the copy passing it on to another comptime parameter passes
  // what it is.
  private static readonly ConditionalWeakTable<Expression, ComptimeValue> Forwarded = new();

  private static Expression Remembered(Expression written, ComptimeValue value)
  {
    Forwarded.AddOrUpdate(written, value);
    return written;
  }

  // An argument given to a parameter taking a type: a type, standing in the
  // call as `none` until the call is made a copy for it, which leaves the
  // argument out.
  private Expression Argument(CallExpression call, Expression argument, int index)
  {
    if (!host.TakesAType(call.Callee, index))
    {
      return Expression(argument);
    }

    if ((Evaluate(argument) as TypeValue
         ?? ((host.TypeNamed(argument) ?? TypeChecker.BuiltinTypeNamed(argument)) is { } named ? new TypeValue(named) : null))
        is { } type)
    {
      return Remembered(new NoneLiteralExpression(Map(argument.Span)), type);
    }

    return Expression(argument);
  }

  public static ComptimeValue? ForwardedArgument(Expression argument) =>
    Forwarded.TryGetValue(argument, out var value) ? value : null;

  // What an expression is while compiling, outside any copy: a literal, a
  // function's name.
  public ComptimeValue? Known(Expression expression) => Evaluate(expression);

  // A value known while compiling, written as code, or null when it has no
  // code form (a type, a field, a struct).
  private Expression? Literal(ComptimeValue value, Span span) => value switch
  {
    PlainValue { Value: long n } => n < 0
      ? new UnaryExpression(UnaryOperator.Negate, new IntLiteralExpression(-n, span), span)
      : new IntLiteralExpression(n, span),
    PlainValue { Value: double d } => new FloatLiteralExpression(d, span),
    PlainValue { Value: string s } => new StringLiteralExpression(s, span),
    PlainValue { Value: bool b } => new BoolLiteralExpression(b, span),
    PlainValue { Value: null } => new NoneLiteralExpression(span),
    ComptimeList list when list.Items.Select(i => Literal(i, span)).ToList() is var items
                           && items.All(i => i is not null) => new ListLiteralExpression(items!, span),
    ComptimeMap map when map.Entries.Select(e => (Key: Literal(e.Key, span), Value: Literal(e.Value, span))).ToList()
                           is var entries && entries.All(e => e.Key is not null && e.Value is not null)
      => new MapLiteralExpression([.. entries.Select(e => new MapEntry(e.Key!, e.Value!, span))], span),
    FunctionValue function => Remembered(Rewritten(function.Reference), function),
    CaseNameValue named => new NameExpression(host.HiddenName(named.Info), span),
    _ => null,
  };

  // A field's default as written, its structs and cases named by their
  // hidden names (see HiddenDefaults).
  private Expression Default(Expression written, TypeSymbol type) =>
    HiddenDefaults.Rewrite(written, type, host.HiddenName, Map, Expression);

  private Expression Expression(Expression expression)
  {
    if (expression is CallExpression call && host.ReflectMember(call.Callee) is { } member
        && Code(member, call) is { } code)
    {
      return code;
    }

    // `value >> std.reflect.get(field)`: the field read
    if (expression is CallExpression { Arguments: [var target, var fieldArgument] } get
        && host.ReflectMember(get.Callee) == "get")
    {
      if (Evaluate(fieldArgument) is FieldValue field)
      {
        return new FieldExpression(Expression(target), field.Name, Map(get.Span));
      }

      // a case's value, in the arm of an each_case that bound it
      if (Evaluate(fieldArgument) is CaseFieldValue value && _caseBindings.TryGetValue((value.Case, value.Index), out var bound))
      {
        return new NameExpression(bound, Map(get.Span));
      }

      diagnostics.Add(new Diagnostic("std.reflect.get needs a field from std.reflect.fields", fieldArgument.Span));
      return new ErrorExpression(Map(get.Span));
    }

    // a struct's name stays code (`Problem(…)` makes one); only reflection
    // and conditions read names as types
    var typeName = expression is NameExpression or FieldExpression && host.TypeNamed(expression) is not null
                   && !(expression is NameExpression { Name: var own } && Lookup(own) is not null);
    if (expression is NameExpression { Name: var typed } && IsTyped(typed))
    {
      return new NameExpression(typed, Map(expression.Span));
    }

    if (!typeName && Evaluate(expression) is { } known)
    {
      if (Literal(known, Map(expression.Span)) is { } literal)
      {
        return literal;
      }

      diagnostics.Add(new Diagnostic(known switch
        {
          TypeValue => "a type only exists while compiling, so it can't be used as a value here",
          FieldValue => "a field from std.reflect.fields only exists while compiling: read its name, or the field with std.reflect.get",
          CaseValue => "a case from std.reflect.cases only exists while compiling: read its name or attributes",
          CaseFieldValue => "a case's value from std.reflect.values only exists while compiling: read it with std.reflect.get",
          ParameterValue => "a parameter from std.reflect.parameters only exists while compiling: read its name or attributes",
          ComptimeStruct => "an attribute only exists while compiling: read its fields, as range.min",
          _ => "this only exists while compiling",
        }, expression.Span));
      return new ErrorExpression(Map(expression.Span));
    }

    return expression switch
    {
      CallExpression e => e with
      {
        Callee = Callee(e.Callee), Arguments = [.. e.Arguments.Select((a, i) => Argument(e, a, i))],
        Span = Map(e.Span),
      },
      IntLiteralExpression e => e with { Span = Map(e.Span) },
      FloatLiteralExpression e => e with { Span = Map(e.Span) },
      StringLiteralExpression e => e with { Span = Map(e.Span) },
      InterpolatedStringExpression e => e with { Parts = [.. e.Parts.Select(Expression)], Span = Map(e.Span) },
      BoolLiteralExpression e => e with { Span = Map(e.Span) },
      NoneLiteralExpression e => e with { Span = Map(e.Span) },
      NameExpression e => e with { Span = Map(e.Span) },
      UnaryExpression e => e with { Operand = Expression(e.Operand), Span = Map(e.Span) },
      BinaryExpression e => e with { Left = Expression(e.Left), Right = Expression(e.Right), Span = Map(e.Span) },
      RangeExpression e => e with { Start = Expression(e.Start), End = Expression(e.End), Span = Map(e.Span) },
      EndlessRangeExpression e => e with { Start = Expression(e.Start), Span = Map(e.Span) },
      ListLiteralExpression e => e with { Elements = [.. e.Elements.Select(Expression)], Span = Map(e.Span) },
      MapLiteralExpression e => e with
      {
        Entries = [.. e.Entries.Select(m => m with { Key = Expression(m.Key), Value = Expression(m.Value), Span = Map(m.Span) })],
        Span = Map(e.Span),
      },
      IfExpression e => If(e),
      ForExpression e => For(e, statement: false),
      TupleExpression e => e with { Elements = [.. e.Elements.Select(Expression)], Span = Map(e.Span) },
      FanOutExpression e => e with { Value = Expression(e.Value), Stages = [.. e.Stages.Select(Expression)], Span = Map(e.Span) },
      BlockExpression e => Block(e),
      ParenthesizedExpression e => e with { Inner = Expression(e.Inner), Span = Map(e.Span) },
      LambdaExpression e => OutsideRounds(() => Scoped(() => e with
      {
        Parameters = [.. e.Parameters.Select(p => { Shadow(p.Name); return Parameter(p); })],
        ReturnType = e.ReturnType is null ? null : Type(e.ReturnType),
        Body = Block(e.Body),
        Span = Map(e.Span),
      })),
      ThenExpression e => Then(e),
      FieldExpression e => e with { Target = Expression(e.Target), Span = Map(e.Span) },
      OptionalPipeExpression e => e with { Value = Expression(e.Value), Stage = Expression(e.Stage), Span = Map(e.Span) },
      SpreadExpression e => e with
      {
        Value = Expression(e.Value), Without = [.. e.Without.Select(w => w with { Span = Map(w.Span) })], Span = Map(e.Span),
      },
      NamedArgumentExpression e => e with { NameSpan = Map(e.NameSpan), Value = Expression(e.Value), Span = Map(e.Span) },
      WithExpression e => e with { Target = Expression(e.Target), Arguments = [.. e.Arguments.Select(Expression)], Span = Map(e.Span) },
      JumpExpression e => e with { Jump = Single(e.Jump), Span = Map(e.Span) },
      PlaceholderPipeExpression e => e with { Value = Expression(e.Value), Stage = Expression(e.Stage), Span = Map(e.Span) },
      PipedValueExpression e => e with { Span = Map(e.Span) },
      ErrorExpression e => e with { Span = Map(e.Span) },
      TryExpression e => e with { Operand = Expression(e.Operand), Span = Map(e.Span) },
      ComptimeExpression e => e with { Inner = Expression(e.Inner), Span = Map(e.Span) },
      MatchExpression e => e with
      {
        Value = Expression(e.Value),
        KeywordSpan = Map(e.KeywordSpan),
        Arms = [.. e.Arms.Select(a => Scoped(() =>
        {
          var pattern = Pattern(a.Pattern);
          return a with { Pattern = pattern, Body = Block(a.Body), Span = Map(a.Span) };
        }))],
        Span = Map(e.Span),
      },
      _ => expression,
    };
  }

  // A callee that is a name or a path stays as written (a function, a
  // struct, a case), unless it names a value known while compiling.
  private Expression Callee(Expression callee) => callee switch
  {
    NameExpression e when Lookup(e.Name) is null => e with { Span = Map(e.Span) },
    FieldExpression e when Evaluate(e.Target) is null && e.Target is NameExpression or FieldExpression
      => e with { Target = Callee(e.Target), Span = Map(e.Span) },
    _ => Expression(callee),
  };

  private Pattern Pattern(Pattern pattern)
  {
    switch (pattern)
    {
      case WildcardPattern p:
        return p with { Span = Map(p.Span) };
      case BindingPattern p:
        Shadow(p.Name);
        return p with { Span = Map(p.Span) };
      case LiteralPattern p:
        return p with { Value = Expression(p.Value), Span = Map(p.Span) };
      case CasePattern p:
        return p with
        {
          NameSpan = Map(p.NameSpan), Arguments = p.Arguments?.Select(Pattern).ToList(), Span = Map(p.Span),
        };
      case NamedPattern p:
        return p with { NameSpan = Map(p.NameSpan), Pattern = Pattern(p.Pattern), Span = Map(p.Span) };
      case TuplePattern p:
        return p with { Elements = [.. p.Elements.Select(Pattern)], Span = Map(p.Span) };
      case OrPattern p:
        return p with { Alternatives = [.. p.Alternatives.Select(Pattern)], Span = Map(p.Span) };
      case ListPattern p:
        if (p.Rest?.Name is { } rest)
        {
          Shadow(rest);
        }

        return p with
        {
          Prefix = [.. p.Prefix.Select(Pattern)],
          Rest = p.Rest is null ? null : p.Rest with { NameSpan = Map(p.Rest.NameSpan), Span = Map(p.Rest.Span) },
          Suffix = [.. p.Suffix.Select(Pattern)],
          Span = Map(p.Span),
        };
      default:
        return pattern;
    }
  }

  private TuplePattern TuplePattern(TuplePattern pattern) => (TuplePattern)Pattern(pattern);

  // A name the code binds hides a value known while compiling of that name.
  private void Shadow(string name)
  {
    if (name != "" && _scopes.Count > 0)
    {
      _scopes[^1][name] = null;
    }
  }

  private T Scoped<T>(Func<T> make)
  {
    _scopes.Add([]);
    try
    {
      return make();
    }
    finally
    {
      _scopes.RemoveAt(_scopes.Count - 1);
    }
  }

  // `if` on a value known while compiling is the branch it takes; a binding
  // `if` on one (`if field >> std.reflect.attribute(Range) -> range`) is its
  // then-branch with the name bound while compiling, or its else-branch.
  private Expression If(IfExpression e)
  {
    var known = Evaluate(e.Condition);
    if (e.Bind is { } bind && known is not null)
    {
      return known is PlainValue { Value: null }
        ? e.Else is null ? new NoneLiteralExpression(Map(e.Span)) : Expression(e.Else)
        : Scoped(() =>
        {
          _scopes[^1][bind] = known;
          return Block(e.Then);
        });
    }

    if (e.Bind is null && known is PlainValue { Value: bool taken })
    {
      return taken
        ? Block(e.Then)
        : e.Else is null ? new NoneLiteralExpression(Map(e.Span)) : Expression(e.Else);
    }

    if (e.Bind is { } name)
    {
      var condition = Expression(e.Condition);
      var then = Scoped(() =>
      {
        Shadow(name);
        return Block(e.Then);
      });
      return e with
      {
        Condition = condition, Then = then, Else = e.Else is null ? null : Expression(e.Else), Span = Map(e.Span),
        BindSpan = e.BindSpan is { } span ? Map(span) : null,
      };
    }

    return e with
    {
      Condition = Expression(e.Condition), Then = Block(e.Then), Else = e.Else is null ? null : Expression(e.Else),
      Span = Map(e.Span),
    };
  }

  // A `for` over a list known while compiling is unrolled: its body once per
  // item, each round with the item bound while compiling. As a statement the
  // rounds follow each other; as a value they are a list of the rounds'
  // values. A round that leaves the loop with break or continue makes it a
  // real loop over the rounds' numbers, each round one branch of an if.
  private Expression For(ForExpression e, bool statement)
  {
    if (e.Pattern is null && Evaluate(e.Iterable) is ComptimeList list)
    {
      var rounds = new List<BlockExpression>();
      var jumps = false;
      foreach (var item in list.Items)
      {
        var outer = (Ordinal, _loopsInRound, _roundJumps);
        // each round has places of its own; code worked out in its written
        // place (ordinal 0, top-level code) keeps them for its first round,
        // so the editor sees the loop's body as written
        Ordinal = Ordinal == 0 && rounds.Count == 0 ? 0 : host.NextOrdinal();
        (_loopsInRound, _roundJumps) = (0, false);
        rounds.Add(Scoped(() =>
        {
          _scopes[^1][e.Variable] = item;
          return Block(e.Body);
        }));
        jumps |= _roundJumps;
        (Ordinal, _loopsInRound, _roundJumps) = outer;
        // the rounds after one that always returns never run
        if (AlwaysReturns(rounds[^1]))
        {
          break;
        }
      }

      if (jumps)
      {
        return RoundLoop(e, rounds, statement);
      }

      if (statement)
      {
        return new BlockExpression([.. rounds.Select(r => new ExpressionStatement(r, r.Span))], Map(e.Span));
      }

      // the rounds' values through a real `for`, so a round giving none adds
      // nothing, as in any `for`: `[…] >> for _value· { _value· }`
      var span = Map(e.Span);
      if (rounds.Count == 0)
      {
        return new ListLiteralExpression([], span);
      }

      const string value = "_value·";
      var each = new BlockExpression([new ExpressionStatement(new NameExpression(value, span), span)], span);
      return new ForExpression(new ListLiteralExpression(rounds, span), value, Map(e.VariableSpan), each, span);
    }

    var iterable = Expression(e.Iterable);
    return Loop(() => Scoped(() =>
    {
      Shadow(e.Variable);
      var pattern = e.Pattern is null ? null : TuplePattern(e.Pattern);
      return e with
      {
        Iterable = iterable, VariableSpan = Map(e.VariableSpan), Body = Block(e.Body), Span = Map(e.Span),
        Pattern = pattern,
      };
    }));
  }

  // `0..n >> for _round· { if _round· == 0 { round 0 } else … { round n-1 } }`,
  // so break and continue in a round leave a real loop. As a statement each
  // round ends in none, so the branches agree.
  private Expression RoundLoop(ForExpression e, IReadOnlyList<BlockExpression> rounds, bool statement)
  {
    const string counter = "_round·";
    var span = Map(e.Span);
    var branches = rounds.Select(r => statement
      ? r with { Statements = [.. r.Statements, new ExpressionStatement(new NoneLiteralExpression(r.Span), r.Span)] }
      : r).ToList();
    Expression chain = branches[^1];
    for (var i = branches.Count - 2; i >= 0; i--)
    {
      var test = new BinaryExpression(BinaryOperator.Equal, new NameExpression(counter, span),
        new IntLiteralExpression(i, span), span);
      chain = new IfExpression(test, branches[i], chain, span);
    }

    var body = chain as BlockExpression ?? new BlockExpression([new ExpressionStatement(chain, span)], span);
    var range = new RangeExpression(new IntLiteralExpression(0, span), new IntLiteralExpression(rounds.Count, span),
      false, span);
    return new ForExpression(range, counter, Map(e.VariableSpan), body, span);
  }

  // A lambda's or local function's body, where a break or continue can't
  // reach a loop around it.
  private T OutsideRounds<T>(Func<T> make)
  {
    var outer = _loopsInRound;
    _loopsInRound = -1;
    try
    {
      return make();
    }
    finally
    {
      _loopsInRound = outer;
    }
  }

  private T Loop<T>(Func<T> make)
  {
    if (_loopsInRound >= 0)
    {
      _loopsInRound++;
    }

    try
    {
      return make();
    }
    finally
    {
      if (_loopsInRound > 0)
      {
        _loopsInRound--;
      }
    }
  }

  private Expression Then(ThenExpression e)
  {
    var value = Expression(e.Value);
    return Scoped(() =>
    {
      Shadow(e.Variable);
      var pattern = e.Pattern is null ? null : TuplePattern(e.Pattern);
      return e with
      {
        Value = value, VariableSpan = Map(e.VariableSpan), Body = Block(e.Body), Span = Map(e.Span), Pattern = pattern,
      };
    });
  }

  private BlockExpression Block(BlockExpression block) => Scoped(() =>
  {
    var statements = new List<Statement>();
    for (var i = 0; i < block.Statements.Count; i++)
    {
      // a loop with statements after it is one; the last is the block's value
      statements.AddRange(Statement(block.Statements[i], last: i == block.Statements.Count - 1));
      // what follows a return worked out while compiling never runs, so it
      // isn't worked out (a compile_error after a loop that found what it
      // looked for isn't raised)
      if (statements.Count > 0 && AlwaysReturns(statements[^1]))
      {
        break;
      }
    }

    return block with { Statements = statements, Span = Map(block.Span) };
  });

  // A statement, as worked out, that always leaves the function: a return,
  // a block holding one, or an if both of whose branches do.
  private static bool AlwaysReturns(Statement statement) => statement switch
  {
    ReturnStatement => true,
    ExpressionStatement { Expression: var e } => AlwaysReturns(e),
    _ => false,
  };

  private static bool AlwaysReturns(Expression expression) => expression switch
  {
    BlockExpression b => b.Statements.Any(AlwaysReturns),
    IfExpression { Else: not null } i => AlwaysReturns(i.Then) && AlwaysReturns(i.Else),
    ParenthesizedExpression p => AlwaysReturns(p.Inner),
    _ => false,
  };

  private Statement Single(Statement statement) =>
    Statement(statement).ToList() is [var one] ? one : new ExpressionStatement(new NoneLiteralExpression(Map(statement.Span)), Map(statement.Span));

  private IEnumerable<Statement> Statement(Statement statement, bool last = false)
  {
    switch (statement)
    {
      case ExpressionStatement { Expression: ForExpression loop } s when !last:
        return [s with { Expression = For(loop, statement: true), Span = Map(s.Span) }];
      case ExpressionStatement s:
        return [s with { Expression = Expression(s.Expression), Span = Map(s.Span) }];
      // a value whose type is written stays a typed bind too, which its
      // reads write back as (a bare `[]` would lose its type)
      case BindStatement { Mutable: false, Type: not null } s when Evaluate(s.Value) is ComptimeList or PlainValue
                                                                  && (_inFunction || Evaluate(s.Value) is ComptimeList):
      {
        var known = Evaluate(s.Value)!;
        var value = Expression(s.Value);
        _scopes[^1][s.Name] = known;
        _scopes[^1][TypedKey(s.Name)] = known;
        return [s with { Value = value, NameSpan = Map(s.NameSpan), Span = Map(s.Span), Type = Type(s.Type) }];
      }
      case BindStatement { Mutable: false } s when Evaluate(s.Value) is { } known
                                                   && (known is TypeValue or FieldValue or ComptimeStruct or ComptimeList
                                                     or CaseValue or CaseFieldValue or ParameterValue
                                                     // in a function a plain one too (its reads become literals);
                                                     // top-level values are globals functions read
                                                     || (_inFunction && known is PlainValue)):
        // kept while compiling only
        _scopes[^1][s.Name] = known;
        _scopes[^1].Remove(TypedKey(s.Name));
        return [];
      case BindStatement s:
      {
        var value = Expression(s.Value);
        Shadow(s.Name);
        return [s with { Value = value, NameSpan = Map(s.NameSpan), Span = Map(s.Span), Type = s.Type is null ? null : Type(s.Type) }];
      }
      case AssignStatement s:
        return [s with
        {
          Value = Expression(s.Value), NameSpan = Map(s.NameSpan), Span = Map(s.Span),
          Fields = s.Fields?.Select(f => (f.Name, Map(f.Span))).ToList(),
        }];
      case WhileStatement s:
        return [Loop(() => s with { Condition = Expression(s.Condition), Body = Block(s.Body), Span = Map(s.Span) })];
      case ContinueStatement s:
        NoteJump();
        return [s with { Span = Map(s.Span) }];
      case BreakStatement s:
        NoteJump();
        return [s with { Value = s.Value is null ? null : Expression(s.Value), Span = Map(s.Span) }];
      case ReturnStatement s:
        return [s with { Value = s.Value is null ? null : Expression(s.Value), Span = Map(s.Span) }];
      case TupleBindStatement s:
      {
        var value = Expression(s.Value);
        return [s with { Value = value, Pattern = TuplePattern(s.Pattern), Span = Map(s.Span) }];
      }
      case TupleAssignStatement s:
        return [s with { Value = Expression(s.Value), Targets = TuplePattern(s.Targets), Span = Map(s.Span) }];
      case LocalFunctionStatement s:
        Shadow(s.Function.Name);
        return [s with
        {
          Function = OutsideRounds(() => Scoped(() =>
          {
            foreach (var parameter in s.Function.Parameters)
            {
              Shadow(parameter.Name);
            }

            return s.Function with
            {
              NameSpan = Map(s.Function.NameSpan),
              Parameters = [.. s.Function.Parameters.Select(Parameter)],
              ReturnType = s.Function.ReturnType is null ? null : Type(s.Function.ReturnType),
              Body = Block(s.Function.Body),
              Span = Map(s.Function.Span),
            };
          })),
          Span = Map(s.Span),
        }];
      default:
        return [statement];
    }
  }

  private void NoteJump()
  {
    if (_loopsInRound == 0)
    {
      _roundJumps = true;
    }
  }
}
