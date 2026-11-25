using System.Runtime.CompilerServices;
using Fors.Syntax;

namespace Fors.Checking;

// Functions that read their type parameter while compiling: `check[T]`
// whose body uses `T` as a value (`std.reflect.fields(T)`). Such a body
// isn't checked as written, since what it means depends on T; each call
// with a concrete type gets a copy of the function for that type (see
// ComptimeExpander), checked with T fixed, and the call goes to the copy.
// Copies are made once the file is checked, so a type told only later in
// the flow is known, and a copy's own calls may ask for more.
internal partial class TypeChecker
{
  private readonly HashSet<FunctionDeclaration> _comptimeFunctions = new(ReferenceEqualityComparer.Instance);

  // Calls waiting for a copy, with the checker of the module declaring the
  // function (this one for its own) and that module's path (null here).
  private readonly List<(CallExpression Call, FunctionDeclaration Function, FunctionTypeSymbol Signature,
    Dictionary<string, TypeSymbol> Bindings, TypeChecker Owner, string? Module)> _comptimeCalls = [];

  // `use common.{check·1}` for a copy a bare name called (`use common.check`),
  // so the compiler finds it as it found the function.
  private readonly List<UseDeclaration> _copyUses = [];

  private readonly List<(FunctionDeclaration Function, IReadOnlyList<TypeSymbol> Types, FunctionDeclaration Copy)>
    _copies = [];

  private readonly List<(FunctionDeclaration Copy, FunctionDeclaration Function, FunctionTypeSymbol Signature,
    Dictionary<string, TypeSymbol> Types)> _copiesToCheck = [];

  private readonly List<(CallExpression Call, CallExpression Rewritten)> _copyCalls = [];

  // While a copy's body is checked: what its type parameters stand for.
  private Dictionary<string, TypeSymbol>? _concreteTypes;

  // While a reflecting function's body is checked as written: its
  // reflection is unknown, and its calls to other reflecting functions are
  // for its copies to make.
  private bool _inReflectingBody;

  // The copies made, for the compilers to compile with the file's functions.
  internal IReadOnlyList<FunctionDeclaration> Copies => [.. _copies.Select(c => c.Copy)];

  private readonly Dictionary<FunctionDeclaration, FunctionDeclaration> _emptied = new(ReferenceEqualityComparer.Instance);

  // The function with an empty body, made once and with its signature, so
  // the compilers see one function each time they ask.
  private FunctionDeclaration Emptied(FunctionDeclaration function)
  {
    if (!_emptied.TryGetValue(function, out var emptied))
    {
      emptied = function with { Body = function.Body with { Statements = [] } };
      _emptied[function] = emptied;
      if (_functionSignatures.TryGetValue(function, out var signature))
      {
        _functionSignatures[emptied] = signature;
      }
    }

    return emptied;
  }

  private void FindComptimeFunctions()
  {
    foreach (var function in _program.Functions.Where(f => f.TypeParameters.Count > 0))
    {
      var names = TypeParameterNames(function.TypeParameters);
      var used = Descendants(function.Body).OfType<NameExpression>().ToList();
      if (!used.Any(n => names.Contains(n.Name)))
      {
        continue;
      }

      _comptimeFunctions.Add(function);
      // its body is only checked in copies, made later (another file's after
      // this module's warnings), so the uses and functions it names count
      // as used by it already
      var reads = Globals.GetValueOrDefault(function.Name) is { } variable
        ? _functionReads.TryGetValue(variable, out var known) ? known : _functionReads[variable] = []
        : null;
      foreach (var name in used)
      {
        _usedUseNames.Add(name.Name);
        if (reads is not null && Globals.GetValueOrDefault(name.Name) is { Kind: SymbolKind.Function } called)
        {
          reads.Add(called);
        }
      }
    }
  }

  private void QueueComptimeCall(CallExpression e, FunctionDeclaration function, FunctionTypeSymbol signature,
    Dictionary<string, TypeSymbol> bindings)
  {
    if (_inReflectingBody)
    {
      return;
    }

    if (_comptimeFunctions.Contains(function))
    {
      _comptimeCalls.Add((e, function, signature, bindings, this, null));
      return;
    }

    foreach (var (path, module) in _imports)
    {
      if (module.Owner is { } owner && owner._comptimeFunctions.Contains(function))
      {
        _comptimeCalls.Add((e, function, signature, bindings, owner, path));
        return;
      }
    }
  }

  private void MakeComptimeCopies()
  {
    while (_comptimeCalls.Count > 0 || _copiesToCheck.Count > 0)
    {
      foreach (var waiting in _comptimeCalls.ToList())
      {
        _comptimeCalls.Remove(waiting);
        var (call, function, signature, bindings, owner, module) = waiting;
        var types = new Dictionary<string, TypeSymbol>();
        var concrete = true;
        foreach (var parameter in function.TypeParameters)
        {
          var type = Resolve(bindings.GetValueOrDefault(parameter.Name, TypeSymbol.Unknown));
          if (!IsConcrete(type))
          {
            _diagnostics.Report(
              $"'{function.Name}' reads its type while compiling, so it needs a known type here, not {type}",
              call.Span, hint: "call it where the type is known, or annotate the value");
            concrete = false;
            break;
          }

          types[parameter.Name] = type;
        }

        if (!concrete)
        {
          continue;
        }

        var copy = owner.CopyFor(function, signature, types);
        if (owner != this)
        {
          owner.CheckCopies();
        }

        var at = Generated(call.Callee.Span.Start);
        Expression callee = new NameExpression(copy.Name, at);
        if (module is not null && call.Callee is FieldExpression path)
        {
          callee = path with { Name = copy.Name, Span = at };
        }
        else if (module is not null)
        {
          _copyUses.Add(new UseDeclaration([.. module.Split('.').Select(p => new UseName(p, at))], null,
            [new UseItem(new UseName(copy.Name, at), null, at)], at));
        }

        var rewritten = call with { Callee = callee };
        _functionTargets[rewritten] = copy;
        SpreadRewrites.Set(call, rewritten);
        _copyCalls.Add((call, rewritten));
      }

      foreach (var (copy, function, signature, types) in _copiesToCheck.ToList())
      {
        _copiesToCheck.Remove((copy, function, signature, types));
        _typeParameters = TypeParameterNames(function.TypeParameters);
        EnterConstraints(function);
        _concreteTypes = types;
        // what a copy reads, the function it was made from reads
        _currentFunction = Globals.GetValueOrDefault(function.Name) ?? Globals[copy.Name];
        CheckFunctionBody(copy.Parameters, (FunctionTypeSymbol)TypeSymbol.Substitute(signature, types), copy.Body,
          copy.ReturnType, $"'{function.Name}'");
        _currentFunction = null;
        _concreteTypes = null;
        _constraints = [];
        _typeParameters = NoTypeParameters;
      }
    }
  }

  // A module's copies asked for by another file, checked and resolved at
  // once (this module's own Check is over).
  private void CheckCopies()
  {
    MakeComptimeCopies();
    ResolvePendingDictionaries();
    FinishComptimeCalls();
    ResolveRecords();
  }

  // After the dictionaries are resolved: a call sent to a copy passes the
  // same, and has the same type.
  private void FinishComptimeCalls()
  {
    foreach (var (call, rewritten) in _copyCalls)
    {
      if (_traitDictionaries.TryGetValue(call, out var dictionaries))
      {
        _traitDictionaries[rewritten] = dictionaries;
      }

      if (_expressionTypes.TryGetValue(call, out var type))
      {
        _expressionTypes[rewritten] = type;
      }
    }
  }

  private static bool IsConcrete(TypeSymbol type) =>
    type != TypeSymbol.Unknown && type is not TypeParameterSymbol && TypeParametersIn(type).All(_ => false)
    && type switch
    {
      ListTypeSymbol t => IsConcrete(t.Element),
      OptionalTypeSymbol t => IsConcrete(t.Inner),
      MapTypeSymbol t => IsConcrete(t.Key) && IsConcrete(t.Value),
      TupleTypeSymbol t => t.Elements.All(IsConcrete),
      _ => true,
    };

  private FunctionDeclaration CopyFor(FunctionDeclaration function, FunctionTypeSymbol signature,
    Dictionary<string, TypeSymbol> types)
  {
    var key = function.TypeParameters.Select(p => types[p.Name]).ToList();
    if (_copies.FirstOrDefault(c => ReferenceEquals(c.Function, function) && c.Types.SequenceEqual(key))
        is { Copy: { } known })
    {
      return known;
    }

    var problems = new List<Diagnostic>();
    var expander = new ComptimeExpander(ReflectMember, TypeNamed, FieldsOf, AttributesOf, problems);
    var copy = expander.Expand(function, types, $"{function.Name}·{_copies.Count + 1}");
    foreach (var problem in problems)
    {
      _diagnostics.Report(problem.Message, problem.Span, hint: problem.Hint);
    }

    _copies.Add((function, key, copy));
    _functionSignatures[copy] = signature;
    var variable = new Variable((FunctionTypeSymbol)TypeSymbol.Substitute(signature, NoBindings), false,
      SymbolKind.Function, copy.NameSpan, copy, Signature: signature);
    Globals[copy.Name] = variable;
    _copiesToCheck.Add((copy, function, signature, types));
    return copy;
  }

  // The std.reflect function a callee names (`std.reflect.fields`,
  // `reflect.fields` after `use std.reflect`, or a name a `use` brings in),
  // or null.
  private string? ReflectMember(Expression callee)
  {
    if (CalleeName(callee) is not { } name)
    {
      return null;
    }

    const string module = "std.reflect";
    var full = ResolveAlias(name);
    if (full.StartsWith(module + ".", StringComparison.Ordinal) && !full[(module.Length + 1)..].Contains('.'))
    {
      return full[(module.Length + 1)..];
    }

    if (name.Contains('.'))
    {
      return null;
    }

    foreach (var use in _program.Uses)
    {
      var path = string.Join('.', use.Path.Select(p => p.Text));
      if (path == module && use.Items?.FirstOrDefault(i => (i.Alias ?? i.Name).Text == name) is { } item)
      {
        return item.Name.Text;
      }

      if (use.Items is null && path.StartsWith(module + ".", StringComparison.Ordinal)
                            && (use.Alias ?? use.Path[^1]).Text == name)
      {
        return use.Path[^1].Text;
      }
    }

    return null;
  }

  // A struct or enum an expression names, as a type.
  private TypeSymbol? TypeNamed(Expression expression)
  {
    if (CalleeName(expression) is not { } name)
    {
      return null;
    }

    if (_structs.GetValueOrDefault(name) is { } structType)
    {
      return new StructTypeSymbol(structType, [.. structType.TypeParameters.Select(_ => TypeSymbol.Unknown)]);
    }

    return _enumTypes.GetValueOrDefault(name) is { } enumType
      ? new EnumTypeSymbol(enumType, [.. enumType.TypeParameters.Select(_ => TypeSymbol.Unknown)])
      : null;
  }

  // A struct's fields while compiling: name, type and attributes.
  private static IReadOnlyList<FieldValue>? FieldsOf(TypeSymbol type)
  {
    if (type is not StructTypeSymbol structType)
    {
      return null;
    }

    var declared = structType.Definition.Declaration.Fields.ToDictionary(f => f.Name);
    return
    [
      .. structType.Fields.Select(f => new FieldValue(f.Name, f.Type,
        declared.TryGetValue(f.Name, out var field) ? [.. field.Attributes.Select(AttributeValue).OfType<ComptimeStruct>()] : [])),
    ];
  }

  // A struct's or an enum's own attributes.
  private static IReadOnlyList<ComptimeStruct> AttributesOf(TypeSymbol type) =>
    type switch
    {
      StructTypeSymbol s => [.. s.Definition.Declaration.Attributes.Select(AttributeValue).OfType<ComptimeStruct>()],
      EnumTypeSymbol e => [.. e.Definition.Declaration.Attributes.Select(AttributeValue).OfType<ComptimeStruct>()],
      _ => [],
    };

  // The structs attributes name, as their files' checkers found them, so a
  // copy made elsewhere can read them.
  private static readonly ConditionalWeakTable<AttributeNode, StructDefinition> AttributeStructs = new();

  // An attribute's value field by field: what it gives, then its struct's
  // defaults; null when its struct wasn't found.
  private static ComptimeStruct? AttributeValue(AttributeNode attribute)
  {
    if (!AttributeStructs.TryGetValue(attribute, out var definition))
    {
      return null;
    }

    var fields = new Dictionary<string, ComptimeValue>();
    foreach (var field in definition.Declaration.Fields)
    {
      if (field.Default is { } value && PlainOf(value) is { } plain)
      {
        fields[field.Name] = plain;
      }
    }

    foreach (var argument in attribute.Arguments.OfType<NamedArgumentExpression>())
    {
      if (PlainOf(argument.Value) is { } plain)
      {
        fields[argument.Name] = plain;
      }
    }

    return new ComptimeStruct(definition, fields);
  }

  // A literal value (an attribute holds only values).
  private static ComptimeValue? PlainOf(Expression expression) => expression switch
  {
    IntLiteralExpression e => new PlainValue(e.Value),
    FloatLiteralExpression e => new PlainValue(e.Value),
    StringLiteralExpression e => new PlainValue(e.Value),
    BoolLiteralExpression e => new PlainValue(e.Value),
    NoneLiteralExpression => new PlainValue(null),
    UnaryExpression { Operator: UnaryOperator.Negate, Operand: IntLiteralExpression n } => new PlainValue(-n.Value),
    UnaryExpression { Operator: UnaryOperator.Negate, Operand: FloatLiteralExpression f } => new PlainValue(-f.Value),
    ParenthesizedExpression e => PlainOf(e.Inner),
    ListLiteralExpression e when e.Elements.Select(PlainOf).ToList() is var items && items.All(i => i is not null)
      => new ComptimeList(items!),
    _ => null,
  };
}
