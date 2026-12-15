using System.Globalization;
using Fors.Checking;
using Fors.Syntax;

namespace Fors.Llvm;

// Functions as values (lambdas, closures, a named function passed along),
// generic functions compiled once per set of types they are used with, and
// Result's operators.
//
// A function value is a pointer to a block: { count, code, release, name,
// captured values... }. Its code takes the block first, then the arguments,
// so a lambda reads what it captured from it; release is the function that
// releases those and frees the block (null for a named function's block,
// a constant). Lambdas capture the locals they use by value, as the VM's
// do.
internal sealed partial class LlvmEmitter
{
  // The type parameters' types while a generic function's copy is written.
  private IReadOnlyDictionary<string, TypeSymbol> _bindings = new Dictionary<string, TypeSymbol>();

  private readonly Dictionary<string, (FunctionDeclaration Declaration, FunctionTypeSymbol Signature)> _generics = [];

  // Each copy of a generic (or standard) function, by its declaration and
  // types, and the copies still to write.
  private readonly Dictionary<string, Function> _instances = [];
  private readonly Dictionary<FunctionDeclaration, string> _declarationKeys = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<string, FunctionDeclaration> _keyedDeclarations = [];
  private readonly Queue<(FunctionDeclaration Declaration, Function Function, Dictionary<string, TypeSymbol> Bindings)>
    _pending = new();

  // While a standard function's copy is written: the other functions of its
  // module, which it calls by their bare names.
  private IReadOnlyDictionary<string, FunctionDeclaration>? _siblings;

  private readonly System.Text.StringBuilder _lambdas = new();

  private const string ClosureIr = "{ i64, ptr, ptr, ptr }";

  // The checker's type, with the type parameters of the copy being written
  // put in.
  private TypeSymbol Bound(TypeSymbol type) =>
    _bindings.Count == 0 ? type : TypeSymbol.Substitute(type, _bindings);

  private TypeSymbol? Declared(Span span) =>
    declared.TryGetValue(span, out var type) ? Bound(type) : null;

  // Generic functions

  // The copy of a generic function for a call's types: the type parameters
  // unified with the arguments' types and what the call gives.
  private Function Instance(FunctionDeclaration declaration, CallExpression call, IReadOnlyList<V> arguments) =>
    Instance(declaration, [.. arguments.Select(a => a.Type)], TypeOf(call));

  private Function Instance(FunctionDeclaration declaration, IReadOnlyList<TypeSymbol> argumentTypes,
    TypeSymbol? result)
  {
    var name = declaration.Name;
    var signature = signatures[declaration];
    var bindings = new Dictionary<string, TypeSymbol>();
    for (var i = 0; i < Math.Min(argumentTypes.Count, signature.Parameters.Count); i++)
    {
      TypeChecker.Unify(signature.Parameters[i], argumentTypes[i], bindings);
    }

    if (result is not null)
    {
      TypeChecker.Unify(signature.ReturnType, result, bindings);
    }

    // a Number nothing tells is an int, as the checker takes it
    foreach (var parameter in declaration.TypeParameters)
    {
      var number = parameter.Constraints.Any(c => c.Name == "Number");
      if (number && bindings.TryGetValue(parameter.Name, out var bound) && bound == TypeSymbol.Unknown)
      {
        bindings[parameter.Name] = TypeSymbol.Int;
      }

      bindings.TryAdd(parameter.Name, number ? TypeSymbol.Int : TypeSymbol.Unknown);
    }

    // a declaration by its name and file, the same in every build; two of
    // one name in one file (two impls' functions) each a number of their own
    if (!_declarationKeys.TryGetValue(declaration, out var id))
    {
      var written = $"{name} {declaration.Span.Start.File}#{declaration.Span.Start.Derived}";
      id = written;
      for (var n = 1; _keyedDeclarations.ContainsKey(id); n++)
      {
        id = $"{written}#{n}";
      }

      _keyedDeclarations[id] = declaration;
      _declarationKeys[declaration] = id;
    }

    // every type parameter the copy is for: its own, and those around it
    // (a conditional impl's T, for one of its functions)
    var parameters = declaration.TypeParameters.Select(p => p.Name)
      .Concat(TypeChecker.TypeParametersIn(signature)).Distinct().ToList();
    foreach (var parameter in parameters)
    {
      bindings.TryAdd(parameter, TypeSymbol.Unknown);
    }

    // by each type's identity, not its name: two modules' Nodes are two types
    var key = $"{id}[{string.Join(", ", parameters.Select(p => TypeId(bindings[p])))}]";
    if (!_instances.TryGetValue(key, out var function))
    {
      var type = (FunctionTypeSymbol)TypeSymbol.Substitute(signature, bindings);
      function = new Function($"@fn.{Mangle(name)}.{Token($"fn {key}")}", type, IsLibrary(declaration.Span));
      _instances[key] = function;
      _pending.Enqueue((declaration, function, bindings));
    }

    return function;
  }

  // Writes every copy asked for, including those the copies ask for.
  private void EmitInstances(System.Text.StringBuilder output)
  {
    var programGlobals = _globals;
    while (_pending.TryDequeue(out var instance))
    {
      _bindings = instance.Bindings;
      _siblings = inputs.Siblings.GetValueOrDefault(instance.Declaration);
      // a module's function sees its module's values
      _globals = _moduleOf.TryGetValue(instance.Declaration, out var module) ? _moduleGlobals[module] : programGlobals;
      output.Append(EmitFunction(instance.Declaration, instance.Function));
      _bindings = new Dictionary<string, TypeSymbol>();
      _siblings = null;
    }

    _globals = programGlobals;
  }

  // Function values

  // A named function as a value: a constant block whose code calls it.
  private V FunctionValue(string name, Function function)
  {
    // one block per compiled function: two impls' `show`s are two blocks
    if (!_functionBlocks.TryGetValue(function.Symbol, out var block))
    {
      block = Named(function.Symbol, ".closure");
      _functionBlocks[function.Symbol] = block;
      var parameters = function.Type.Parameters.Select((p, i) => $"{Ir(p)} %a{i}").ToList();
      var returns = ReturnIr(function.Type.ReturnType);
      var passed = string.Join(", ", parameters);
      var call = $"call {returns} {function.Symbol}({passed})";
      var body = returns == "void" ? $"  {call}\n  ret void\n" : $"  %r = {call}\n  ret {returns} %r\n";
      _lambdas.Append($"define internal {returns} {block}.code({string.Join(", ", ["ptr %env", .. parameters])}) {{\n"
                      + $"entry:\n{body}}}\n\n");
      _globalDefinitions.Append($"{block} = internal global {ClosureIr} "
                                + $"{{ i64 -1, ptr {block}.code, ptr null, ptr {Text("fn " + name)} }}\n");
    }

    return new V(block, function.Type);
  }

  private readonly Dictionary<string, string> _functionBlocks = [];

  // A native (or a standard library Fors function) used as a value, for
  // the type it is used as: a constant block whose code calls it. Printed
  // as the VM prints it, `<native fn print>`, `<native fn std.lists.max>`
  // or `<fn abs>` for one written in Fors.
  private V NativeValue(Expression expression, NativeFunctionDeclaration native)
  {
    if (TypeOf(expression) is not FunctionTypeSymbol type)
    {
      return Unsupported("this function as a value", expression.Span);
    }

    var module = inputs.Modules.GetValueOrDefault(native);
    var name = module is null ? native.Name : $"{module}.{native.Name}";
    var written = inputs.Bodies.TryGetValue(native, out var body);
    return WrapperValue($"native {name}", written ? $"fn {native.Name}" : $"native fn {name}", type,
      expression.Span, arguments =>
      {
        if (written)
        {
          return CallFunction(Instance(body!, [.. arguments.Select(a => a.Type)], type.ReturnType), arguments,
            expression.Span);
        }

        var call = new CallExpression(expression,
          [.. arguments.Select((_, i) => new NameExpression($"argument{i}", expression.Span))], expression.Span);
        return EmitBuiltin(name, [.. arguments], call, type.ReturnType);
      });
  }

  // A case holding values used as a function (`xs >> map(Ok)`): a constant
  // block whose code makes the case of its arguments.
  private V CaseValue(EnumTypeSymbol enumType, EnumCaseInfo info, FunctionTypeSymbol type, Span span) =>
    WrapperValue($"case {TypeId(enumType)}.{info.Index}", $"fn {info.Name}", type, span,
      arguments => MakeCase(enumType, info,
        [.. arguments.Select((a, i) => Coerce(a, enumType.ValueTypes(info)[i], span))]));

  // A constant block for a function of the given type whose code is
  // written by `body` from its arguments (each the code's own), one per key
  // and type, so the same function used twice is the same value. With a
  // type the checker couldn't tell, the block has no code: it can only be
  // printed and compared, as nothing can call it.
  private V WrapperValue(string key, string shown, FunctionTypeSymbol type, Span span, Func<List<V>, V> body)
  {
    var cacheKey = $"{key} {TypeId(type)}";
    if (!_functionBlocks.TryGetValue(cacheKey, out var block))
    {
      block = $"@closure.{Token($"closure {cacheKey}")}";
      _functionBlocks[cacheKey] = block;
      var code = "null";
      if (!type.Parameters.Any(p => p == TypeSymbol.Unknown || HasUnknown(p))
          && type.ReturnType != TypeSymbol.Unknown && !HasUnknown(type.ReturnType))
      {
        code = $"{block}.code";
        var saved = SaveState();
        StartFunction(inMain: false, type.ReturnType, code);
        // its errors are reported where it is called from, as the VM does
        _f.Library = true;
        var incoming = new List<string> { "ptr %env" };
        var arguments = new List<V>();
        for (var i = 0; i < type.Parameters.Count; i++)
        {
          incoming.Add($"{Ir(type.Parameters[i])} %a{i}");
          arguments.Add(new V($"%a{i}", type.Parameters[i]));
        }

        var value = body(arguments);
        FinishBody(value, type.ReturnType, span);
        _lambdas.Append($"define internal {ReturnIr(type.ReturnType)} {code}({string.Join(", ", incoming)}) {{\n"
                        + $"entry:\n{BodyText()}}}\n\n");
        RestoreState(saved);
      }

      _globalDefinitions.Append($"{block} = internal global {ClosureIr} "
                                + $"{{ i64 -1, ptr {code}, ptr null, ptr {Text(shown)} }}\n");
    }

    return new V(block, type);
  }

  // A trait's function used as a value (`xs >> map(show)`): the impl's
  // function for the types it is used with, as a value.
  private V? TraitFunctionValue(Expression e) =>
    inputs.TraitTargets.TryGetValue(e, out var target) && ImplFunction(target) is { } impl
                                                      && TypeOf(e) is FunctionTypeSymbol type
      ? FunctionValue(impl.Name, Instance(impl, type.Parameters, type.ReturnType))
      : null;

  // `fn(x) { … }`: its code written as a function of its own, and a new
  // block holding the locals it uses.
  private V EmitLambda(LambdaExpression e) =>
    TypeOf(e) is FunctionTypeSymbol type
      ? EmitClosure(e.Parameters, e.Body, type, self: null)
      : Unsupported("this lambda", e.Span);

  // A generic local function (`fn both[U](x: U): [U]` in a block): a closure
  // per set of types the rest of its block uses it with, made where it is
  // declared, each in a local of its own (name.copyN); its uses load the one
  // for their types. Each copy's body is written with its type parameters
  // bound, and calls itself through the block it gets, as any local
  // function does.
  private readonly Dictionary<string, (FunctionDeclaration Function, FunctionTypeSymbol Declared,
    Dictionary<string, string> Instances)> _genericLocals = [];

  private void EmitGenericLocalFunction(LocalFunctionStatement s, IEnumerable<Statement> rest)
  {
    var function = s.Function;
    if (!inputs.LocalSignatures.TryGetValue(function, out var declared))
    {
      Unsupported("this local function", function.NameSpan);
      return;
    }

    var instances = new Dictionary<string, string>();
    _genericLocals[function.Name] = (function, declared, instances);
    var uses = rest.SelectMany(TypeChecker.Descendants).ToList();
    var callees = uses.OfType<CallExpression>().Select(c => c.Callee).OfType<NameExpression>()
      .Where(n => n.Name == function.Name).ToHashSet(ReferenceEqualityComparer.Instance);
    var found = uses.OfType<CallExpression>().Where(c => c.Callee is NameExpression n && n.Name == function.Name)
      .Select(c => LocalBindings(function, declared, c))
      .Concat(uses.OfType<NameExpression>().Where(n => n.Name == function.Name && !callees.Contains(n))
        .Select(n => LocalBindings(function, declared, n)));
    foreach (var bindings in found)
    {
      var key = LocalKey(function, bindings);
      if (instances.ContainsKey(key))
      {
        continue;
      }

      var type = (FunctionTypeSymbol)TypeSymbol.Substitute(declared, bindings);
      var saved = _bindings;
      _bindings = new Dictionary<string, TypeSymbol>(saved.Concat(bindings).GroupBy(p => p.Key)
        .ToDictionary(g => g.Key, g => g.Last().Value));
      var value = EmitClosure(function.Parameters, function.Body, type, self: function.Name);
      _bindings = saved;
      if (IsDead(value))
      {
        return;
      }

      var localName = $"{function.Name}.copy{instances.Count}";
      Store(Local(localName, type), value);
      instances[key] = localName;
    }
  }

  // A use of a generic local function: the types its type parameters stand
  // for there, from a call's arguments and value, or a value's type.
  private Dictionary<string, TypeSymbol> LocalBindings(FunctionDeclaration function, FunctionTypeSymbol declared,
    Expression use)
  {
    var bindings = new Dictionary<string, TypeSymbol>();
    if (use is CallExpression call)
    {
      for (var i = 0; i < Math.Min(call.Arguments.Count, declared.Parameters.Count); i++)
      {
        if (TypeOf(call.Arguments[i]) is { } argument)
        {
          TypeChecker.Unify(declared.Parameters[i], argument, bindings);
        }
      }

      if (TypeOf(call) is { } result)
      {
        TypeChecker.Unify(declared.ReturnType, result, bindings);
      }
    }
    else if (TypeOf(use) is FunctionTypeSymbol type)
    {
      TypeChecker.Unify(declared, type, bindings);
    }

    foreach (var parameter in function.TypeParameters)
    {
      bindings.TryAdd(parameter.Name, TypeSymbol.Unknown);
    }

    return bindings;
  }

  private string LocalKey(FunctionDeclaration function, Dictionary<string, TypeSymbol> bindings) =>
    string.Join(", ", function.TypeParameters.Select(p => TypeId(bindings[p.Name])));

  // The copy of a generic local function a use of its name goes to: the
  // local holding it, or the one a closure copied it into.
  private Variable? GenericLocal(Expression use, string name) =>
    _genericLocals.TryGetValue(name, out var local)
    && local.Instances.TryGetValue(LocalKey(local.Function, LocalBindings(local.Function, local.Declared, use)),
      out var instance)
      ? Lookup(instance)
      : null;

  // `fn twice(n: int): int { … }` in a block: a function value bound to a
  // local of its name, which its own body calls through the block it gets.
  private void EmitLocalFunction(LocalFunctionStatement s)
  {
    var function = s.Function;
    if (function.TypeParameters.Count > 0 || Declared(function.NameSpan) is not FunctionTypeSymbol type)
    {
      Unsupported("this local function", function.NameSpan);
      return;
    }

    var value = EmitClosure(function.Parameters, function.Body, type, self: function.Name);
    if (!IsDead(value))
    {
      Store(Local(function.Name, type), value);
    }
  }

  // Local functions written one after another are a group whose members
  // call each other. They share one layout of block, holding everything
  // any of them copies from around it, so a member calls a sibling's code
  // with its own block, and no member's block holds another's: a group
  // never makes a cycle that reference counting couldn't free.
  private sealed record LocalGroup(
    string BlockIr,
    int Size,
    string Release,
    IReadOnlyList<(string Name, Variable Variable)> Captured,
    IReadOnlyDictionary<string, (string Code, FunctionTypeSymbol Type)> Members);

  // The group whose member's body is being written (none inside a lambda
  // in it, which copies the siblings it uses instead).
  private LocalGroup? _group;

  // A sibling of the member being written, unless a local hides its name.
  private (string Code, FunctionTypeSymbol Type)? SiblingAt(string name) =>
    _group is not null && LookupLocal(name) is null && _group.Members.TryGetValue(name, out var member)
      ? member
      : null;

  // A sibling as a value: a block of its own, copying the group's values.
  private V SiblingValue(string name, (string Code, FunctionTypeSymbol Type) sibling)
  {
    var group = _group!;
    var block = Temp();
    Emit($"{block} = call ptr @fors_alloc(i64 {group.Size})");
    Emit($"store i64 1, ptr {block}");
    StoreField(group.BlockIr, block, 1, "ptr", sibling.Code);
    StoreField(group.BlockIr, block, 2, "ptr",
      ClosureVtable(group.Release, group.BlockIr, group.Size, [.. group.Captured.Select(c => c.Variable.Type)]));
    StoreField(group.BlockIr, block, 3, "ptr", Text("fn " + name));
    for (var i = 0; i < group.Captured.Count; i++)
    {
      var type = group.Captured[i].Variable.Type;
      var address = Temp();
      Emit($"{address} = getelementptr inbounds {group.BlockIr}, ptr %env, i32 0, i32 {i + 4}");
      var value = new V(Temp(), type);
      Emit($"{value.Ir} = load {Ir(type)}, ptr {address}");
      Retain(value);
      StoreField(group.BlockIr, block, i + 4, Ir(type), value.Ir);
    }

    return new V(block, sibling.Type);
  }

  // The siblings a lambda inside a member's body uses, made as locals first
  // so the lambda copies them as it copies any local.
  private void MakeSiblingsUsed(IEnumerable<string> names)
  {
    foreach (var name in names)
    {
      if (SiblingAt(name) is { } sibling)
      {
        Store(Local(name, sibling.Type), SiblingValue(name, sibling));
      }
    }
  }

  private void EmitLocalFunctionGroup(IReadOnlyList<LocalFunctionStatement> statements)
  {
    var members = new List<(FunctionDeclaration Function, FunctionTypeSymbol Type)>();
    foreach (var statement in statements)
    {
      var function = statement.Function;
      if (function.TypeParameters.Count > 0 || Declared(function.NameSpan) is not FunctionTypeSymbol type)
      {
        Unsupported("this local function", function.NameSpan);
        return;
      }

      members.Add((function, type));
    }

    // what any member copies from around it, once
    var names = members.Select(m => m.Function.Name).ToHashSet();
    var captured = new List<(string Name, Variable Variable)>();
    foreach (var (function, _) in members)
    {
      var parameters = function.Parameters.Select(p => p.Name).ToHashSet();
      foreach (var name in TypeChecker.Descendants(function.Body).OfType<NameExpression>().Select(n => n.Name))
      {
        if (!parameters.Contains(name) && !names.Contains(name) && captured.All(c => c.Name != name)
            && LookupLocal(name) is { } variable)
        {
          captured.Add((name, variable));
        }
      }
    }

    var id = Inner("group");
    var blockIr = $"{{ i64, ptr, ptr, ptr{string.Concat(captured.Select(c => $", {Ir(c.Variable.Type)}"))} }}";
    var size = Layout([TypeSymbol.Int, TypeSymbol.Int, TypeSymbol.Int, TypeSymbol.Int,
      .. captured.Select(c => c.Variable.Type)]).Size;
    var release = Named(id, ".release");
    var codes = members.Select((m, i) => (m.Function.Name, (Code: Named(id, $".{i}"), m.Type)))
      .ToDictionary(m => m.Name, m => m.Item2);
    var group = new LocalGroup(blockIr, size, release, captured, codes);

    // each member's code, seeing its siblings
    foreach (var (function, type) in members)
    {
      var saved = SaveState();
      StartFunction(inMain: false, type.ReturnType, codes[function.Name].Code);
      StartSubprogram(function.Name, function.Span);
      _group = group;
      FindMoves([function.Body]);
      var incoming = new List<string> { "ptr %env" };
      for (var i = 0; i < function.Parameters.Count; i++)
      {
        var name = $"%p.{i}";
        incoming.Add($"{Ir(type.Parameters[i])} {name}");
        Store(Local(function.Parameters[i].Name, type.Parameters[i], argument: i + 1), new V(name, type.Parameters[i]));
      }

      Store(Local(function.Name, type, owned: false), new V("%env", type));
      var parameters = function.Parameters.Select(p => p.Name).ToHashSet();
      for (var i = 0; i < captured.Count; i++)
      {
        if (parameters.Contains(captured[i].Name))
        {
          continue;
        }

        var address = Temp();
        Emit($"{address} = getelementptr inbounds {blockIr}, ptr %env, i32 0, i32 {i + 4}");
        var value = Temp();
        Emit($"{value} = load {Ir(captured[i].Variable.Type)}, ptr {address}");
        Store(Local(captured[i].Name, captured[i].Variable.Type, owned: false),
          new V(value, captured[i].Variable.Type));
      }

      StartBody(["ptr", .. type.Parameters.Select(Ir)], function.Body);
      var body = EmitBlock(function.Body, used: !IsVoid(type.ReturnType));
      FinishBody(body, type.ReturnType, function.Body.Span);
      _lambdas.Append($"define internal {ReturnIr(type.ReturnType)} {codes[function.Name].Code}"
                      + $"({string.Join(", ", incoming)}){DebugAttachment} {{\nentry:\n{BodyText()}}}\n\n");
      RestoreState(saved);
    }

    // releasing a member's block: what it copied, then the block
    {
      var saved = SaveState();
      StartFunction(inMain: false, TypeSymbol.None);
      for (var i = 0; i < captured.Count; i++)
      {
        if (!IsCounted(captured[i].Variable.Type))
        {
          continue;
        }

        var address = Temp();
        Emit($"{address} = getelementptr inbounds {blockIr}, ptr %o, i32 0, i32 {i + 4}");
        var value = Temp();
        Emit($"{value} = load {Ir(captured[i].Variable.Type)}, ptr {address}");
        Release(new V(value, captured[i].Variable.Type));
      }

      Emit($"call void @fors_free(ptr %o, i64 {size})");
      Terminate("ret void");
      _lambdas.Append($"define internal void {release}(ptr %o) {{\nentry:\n{BodyText()}}}\n\n");
      RestoreState(saved);
    }

    // each member's block, made where the group stands
    foreach (var (function, type) in members)
    {
      var block = Temp();
      Emit($"{block} = call ptr @fors_alloc(i64 {size})");
      Emit($"store i64 1, ptr {block}");
      StoreField(blockIr, block, 1, "ptr", codes[function.Name].Code);
      StoreField(blockIr, block, 2, "ptr",
        ClosureVtable(release, blockIr, size, [.. captured.Select(c => c.Variable.Type)]));
      StoreField(blockIr, block, 3, "ptr", Text("fn " + function.Name));
      for (var i = 0; i < captured.Count; i++)
      {
        var value = Load(captured[i].Variable);
        StoreField(blockIr, block, i + 4, Ir(value.Type), value.Ir);
      }

      Store(Local(function.Name, type), new V(block, type));
    }
  }

  // A function value made where it stands: its code written as a function
  // of its own, and a new block holding the locals around it that it uses.
  // A local function (self) reads itself from the block it is called with.
  private V EmitClosure(IReadOnlyList<ParameterDeclaration> parameterDeclarations, BlockExpression functionBody,
    FunctionTypeSymbol type, string? self)
  {
    var e = (Parameters: parameterDeclarations, Body: functionBody);

    // the locals around it that it uses, each copied in
    var parameters = e.Parameters.Select(p => p.Name).ToHashSet();
    if (self is not null)
    {
      parameters.Add(self);
    }

    var used = TypeChecker.Descendants(e.Body).OfType<NameExpression>().Select(n => n.Name)
      .Where(n => !parameters.Contains(n)).Distinct().ToList();
    // a generic local function used in it: each of its copies
    used.AddRange(used.Where(_genericLocals.ContainsKey).SelectMany(n => _genericLocals[n].Instances.Values).ToList());
    MakeSiblingsUsed(used);
    var captured = used
      .Select(n => (Name: n, Variable: LookupLocal(n))).Where(c => c.Variable is not null)
      .Select(c => (c.Name, Variable: c.Variable!)).ToList();

    var code = Inner("lambda");
    var fields = string.Concat(captured.Select(c => $", {Ir(c.Variable.Type)}"));
    var blockIr = $"{{ i64, ptr, ptr, ptr{fields} }}";
    var size = Layout([TypeSymbol.Int, TypeSymbol.Int, TypeSymbol.Int, TypeSymbol.Int,
      .. captured.Select(c => c.Variable.Type)]).Size;

    var saved = SaveState();
    StartFunction(inMain: false, type.ReturnType, code);
    StartSubprogram(self ?? "fn", e.Body.Span);
    FindMoves([e.Body]);
    var incoming = new List<string> { "ptr %env" };
    for (var i = 0; i < e.Parameters.Count; i++)
    {
      var parameterType = type.Parameters[i];
      var name = $"%p.{i}";
      incoming.Add($"{Ir(parameterType)} {name}");
      Store(Local(e.Parameters[i].Name, parameterType, argument: i + 1), new V(name, parameterType));
    }

    if (self is not null)
    {
      Store(Local(self, type, owned: false), new V("%env", type));
    }

    for (var i = 0; i < captured.Count; i++)
    {
      var address = Temp();
      Emit($"{address} = getelementptr inbounds {blockIr}, ptr %env, i32 0, i32 {i + 4}");
      var value = Temp();
      Emit($"{value} = load {Ir(captured[i].Variable.Type)}, ptr {address}");
      Store(Local(captured[i].Name, captured[i].Variable.Type, owned: false),
        new V(value, captured[i].Variable.Type));
    }

    StartBody(["ptr", .. type.Parameters.Select(Ir)], e.Body);
    var body = EmitBlock(e.Body, used: !IsVoid(type.ReturnType));
    FinishBody(body, type.ReturnType, e.Body.Span);
    _lambdas.Append($"define internal {ReturnIr(type.ReturnType)} {code}({string.Join(", ", incoming)}){DebugAttachment} {{\n"
                    + $"entry:\n{BodyText()}}}\n\n");

    // releasing the block: what it captured, then the block
    StartFunction(inMain: false, TypeSymbol.None);
    for (var i = 0; i < captured.Count; i++)
    {
      if (!IsCounted(captured[i].Variable.Type))
      {
        continue;
      }

      var address = Temp();
      Emit($"{address} = getelementptr inbounds {blockIr}, ptr %o, i32 0, i32 {i + 4}");
      var value = Temp();
      Emit($"{value} = load {Ir(captured[i].Variable.Type)}, ptr {address}");
      Release(new V(value, captured[i].Variable.Type));
    }

    Emit($"call void @fors_free(ptr %o, i64 {size})");
    Terminate("ret void");
    _lambdas.Append($"define internal void {code}.release(ptr %o) {{\nentry:\n{BodyText()}}}\n\n");
    RestoreState(saved);

    // the block, made where the lambda stands
    var block = Temp();
    Emit($"{block} = call ptr @fors_alloc(i64 {size})");
    Emit($"store i64 1, ptr {block}");
    StoreField(blockIr, block, 1, "ptr", code);
    StoreField(blockIr, block, 2, "ptr",
      ClosureVtable($"{code}.release", blockIr, size, [.. captured.Select(c => c.Variable.Type)]));
    StoreField(blockIr, block, 3, "ptr", Text("fn " + (self ?? "lambda")));
    for (var i = 0; i < captured.Count; i++)
    {
      var value = Load(captured[i].Variable);
      StoreField(blockIr, block, i + 4, Ir(value.Type), value.Ir);
    }

    return new V(block, type);
  }

  private void StoreField(string blockIr, string block, int index, string type, string value)
  {
    var address = Temp();
    Emit($"{address} = getelementptr inbounds {blockIr}, ptr {block}, i32 0, i32 {index}");
    Emit($"store {type} {value}, ptr {address}");
  }

  private Variable? LookupLocal(string name)
  {
    for (var i = _scopes.Count - 1; i >= 0; i--)
    {
      if (_scopes[i].TryGetValue(name, out var variable))
      {
        return variable;
      }
    }

    return null;
  }

  // Calls a function value with the arguments; both are released after.
  private V CallValue(V callee, IReadOnlyList<V> arguments, CallExpression e) =>
    CallCode(code: null, callee, (FunctionTypeSymbol)callee.Type, arguments, e, releaseBlock: true);

  // Calls a function's code with a block and the arguments: the block's
  // own code, or (for a group's sibling) the code given.
  private V CallCode(string? code, V block, FunctionTypeSymbol type, IReadOnlyList<V> arguments, CallExpression e,
    bool releaseBlock)
  {
    // a function whose types the checker couldn't tell can't be called
    if (arguments.Count != type.Parameters.Count
        || type.Parameters.Any(p => p == TypeSymbol.Unknown || HasUnknown(p)))
    {
      return Unsupported($"calling a {type}", e.Span);
    }

    var passed = new List<V>();
    for (var i = 0; i < arguments.Count; i++)
    {
      var converted = Coerce(arguments[i], type.Parameters[i], i < e.Arguments.Count ? e.Arguments[i].Span : e.Span);
      if (IsDead(converted))
      {
        return V.Never;
      }

      passed.Add(converted);
    }

    if (code is null)
    {
      var address = Temp();
      Emit($"{address} = getelementptr inbounds {ClosureIr}, ptr {block.Ir}, i32 0, i32 1");
      code = Temp();
      Emit($"{code} = load ptr, ptr {address}");
    }

    var list = string.Join(", ", [$"ptr {block.Ir}", .. passed.Select(a => $"{Ir(a.Type)} {a.Ir}")]);

    // only with a block the function is lent, which outlives its call
    if (!releaseBlock && IsTailCall(e, type.ReturnType))
    {
      return TailCall(code, ["ptr", .. type.Parameters.Select(Ir)], list, type.ReturnType);
    }

    CheckStack(e.Span);

    // a function value may be one the library made (a sequence's pull)
    var saved = EnterLibrary(releaseBlock, e.Span);
    var result = V.None;
    if (IsVoid(type.ReturnType))
    {
      Emit($"call void {code}({list})");
    }
    else
    {
      var value = Temp();
      Emit($"{value} = call {Ir(type.ReturnType)} {code}({list})");
      result = new V(value, type.ReturnType);
    }

    LeaveLibrary(saved);

    // the function owns the arguments now; the block is only lent to it
    if (releaseBlock)
    {
      Release(block);
    }

    CheckFailing();
    return result;
  }

  // A function value as one of another type: a block holding it, whose
  // code converts each argument to the type the function takes, calls it,
  // and converts what it gives; it shows as the function it holds.
  private const string ConvertedIr = "{ i64, ptr, ptr, ptr, ptr }";

  private V ConvertFunction(V value, FunctionTypeSymbol from, FunctionTypeSymbol to, Span span)
  {
    var parameters = to.Parameters.Select((p, i) => $"{Ir(p)} %a{i}");
    var code = Helper($"converted.{TypeId(from)}", to, ReturnIr(to.ReturnType),
      string.Join(", ", ["ptr %env", .. parameters]), () =>
      {
        var held = Temp();
        Emit($"{held} = getelementptr inbounds {ConvertedIr}, ptr %env, i32 0, i32 4");
        var original = Temp();
        Emit($"{original} = load ptr, ptr {held}");
        var arguments = new List<string> { $"ptr {original}" };
        for (var i = 0; i < to.Parameters.Count; i++)
        {
          var argument = Coerce(new V($"%a{i}", to.Parameters[i]), from.Parameters[i], span);
          arguments.Add($"{Ir(from.Parameters[i])} {argument.Ir}");
        }

        var codeAddress = Temp();
        Emit($"{codeAddress} = getelementptr inbounds {ClosureIr}, ptr {original}, i32 0, i32 1");
        var originalCode = Temp();
        Emit($"{originalCode} = load ptr, ptr {codeAddress}");
        if (IsVoid(from.ReturnType))
        {
          Emit($"call void {originalCode}({string.Join(", ", arguments)})");
          Terminate(IsVoid(to.ReturnType) ? "ret void" : $"ret {Ir(to.ReturnType)} {Zero(to.ReturnType)}");
          return;
        }

        var result = Temp();
        Emit($"{result} = call {Ir(from.ReturnType)} {originalCode}({string.Join(", ", arguments)})");
        var converted = Coerce(new V(result, from.ReturnType), to.ReturnType, span);
        Terminate(IsVoid(to.ReturnType) ? "ret void" : $"ret {Ir(to.ReturnType)} {converted.Ir}");
      });
    var release = Helper($"converted.release.{TypeId(from)}", to, "void", "ptr %o", () =>
    {
      var held = Temp();
      Emit($"{held} = getelementptr inbounds {ConvertedIr}, ptr %o, i32 0, i32 4");
      var original = Temp();
      Emit($"{original} = load ptr, ptr {held}");
      Release(new V(original, from));
      Emit("call void @fors_free(ptr %o, i64 40)");
      Terminate("ret void");
    });

    var nameAddress = Temp();
    Emit($"{nameAddress} = getelementptr inbounds {ClosureIr}, ptr {value.Ir}, i32 0, i32 3");
    var name = Temp();
    Emit($"{name} = load ptr, ptr {nameAddress}");
    var block = Temp();
    Emit($"{block} = call ptr @fors_alloc(i64 40)");
    Emit($"store i64 1, ptr {block}");
    StoreField(ConvertedIr, block, 1, "ptr", code);
    StoreField(ConvertedIr, block, 2, "ptr", ClosureVtable(release, ConvertedIr, 40, [from]));
    StoreField(ConvertedIr, block, 3, "ptr", name);
    StoreField(ConvertedIr, block, 4, "ptr", value.Ir);
    return new V(block, to);
  }

  // The function releasing a function value's block when its last
  // reference goes (a constant's count is -1, so never).
  private string ReleaseClosure() =>
    Helper("release", new FunctionTypeSymbol([], TypeSymbol.None), "void", "ptr %o", () =>
    {
      var last = Temp();
      Emit($"{last} = call zeroext i1 @fors_object_release(ptr %o)");
      var free = NewLabel("free");
      var done = NewLabel("done");
      Terminate($"br i1 {last}, label %{free}, label %{done}");
      StartBlock(free);
      var address = Temp();
      Emit($"{address} = getelementptr inbounds {ClosureIr}, ptr %o, i32 0, i32 2");
      var vtable = Temp();
      Emit($"{vtable} = load ptr, ptr {address}");
      var release = Temp();
      Emit($"{release} = load ptr, ptr {vtable}");
      Emit($"call void {release}(ptr %o)");
      Terminate($"br label %{done}");
      StartBlock(done);
      Terminate("ret void");
    });

  // Writing a function the way the VM shows one: `<fn name>`, its block
  // holding what goes between the brackets.
  private void WriteFunction(string builder, V value)
  {
    WriteBytes(builder, "<");
    var address = Temp();
    Emit($"{address} = getelementptr inbounds {ClosureIr}, ptr {value.Ir}, i32 0, i32 3");
    var name = Temp();
    Emit($"{name} = load ptr, ptr {address}");
    Emit($"call void @fors_write_text(ptr {builder}, ptr {name})");
    WriteBytes(builder, ">");
  }

  // The state of the function being written, put aside while another (a
  // lambda's code) is written.
  private sealed record FunctionState(
    Body Body,
    List<Dictionary<string, Variable>> Scopes,
    List<List<Variable>> Owned,
    Stack<Loop> Loops,
    Stack<Variable> Piped,
    bool InMain,
    int BlockDepth,
    TypeSymbol Returns,
    LocalGroup? Group,
    Dictionary<NameExpression, bool> LastUses,
    Dictionary<NameExpression, bool> Overwritten,
    List<int> Repeats);

  private FunctionState SaveState()
  {
    var state = new FunctionState(_f, _scopes, _owned, _loops, _piped, _inMain, _blockDepth, _returns, _group,
      _lastUses, _overwritten, _repeats);
    _group = null;
    _lastUses = new Dictionary<NameExpression, bool>(ReferenceEqualityComparer.Instance);
    _overwritten = new Dictionary<NameExpression, bool>(ReferenceEqualityComparer.Instance);
    _repeats = [];
    _scopes = [];
    _owned = [];
    _loops = new Stack<Loop>();
    _piped = new Stack<Variable>();
    return state;
  }

  private void RestoreState(FunctionState state)
  {
    (_f, _scopes, _owned, _loops, _piped, _inMain, _blockDepth, _returns, _group, _lastUses, _overwritten, _repeats) = (state.Body,
      state.Scopes, state.Owned, state.Loops, state.Piped, state.InMain, state.BlockDepth, state.Returns, state.Group,
      state.LastUses, state.Overwritten, state.Repeats);
  }

  // Traits

  // The function a trait call goes to: the impl's (or the trait's default
  // body) for the type it was checked with, or inside a generic function's
  // copy, for the type its type parameter stands for there. Null when it
  // can't be told, or isn't compiled from a body (the prelude's Number).
  private FunctionDeclaration? ImplFunction(TraitTarget target)
  {
    var function = target switch
    {
      ImplTarget impl => impl.Function,
      ConditionalImplTarget impl => impl.Function,
      DictionaryTarget dictionary when _bindings.TryGetValue(dictionary.TypeParameter, out var type)
                                       && (dictionary.Definition ?? inputs.Traits.GetValueOrDefault(dictionary.Trait))
                                         is { } trait
                                       && TypeChecker.FindImpl(trait, type) is { } found =>
        found.Functions[dictionary.Index],
      _ => null,
    };
    return function is not null && signatures.ContainsKey(function) ? function : null;
  }

  // A struct's or enum's order written by hand (`impl Ordered for Card`):
  // its `compare` function, or null.
  private FunctionDeclaration? HandOrder(TypeSymbol type) =>
    type switch
    {
      StructTypeSymbol { Definition.HandOrdered: true } s => s.Definition.Declaration,
      EnumTypeSymbol { Definition.HandOrdered: true } e => (object)e.Definition.Declaration,
      _ => null,
    } is { } declaration && inputs.HandOrders.TryGetValue(declaration, out var compare)
    && signatures.ContainsKey(compare)
      ? compare
      : null;

  // Result

  private static bool IsResult(TypeSymbol type) =>
    type is EnumTypeSymbol { Definition.Name: "Result" } e && e.Definition.Cases is [{ Name: "Ok" }, { Name: "Err" }];

  // Whether a Result is an Ok.
  private string IsOk(V result)
  {
    var tag = CaseOf(result);
    var ok = Temp();
    Emit($"{ok} = icmp eq i64 {tag}, 0");
    return ok;
  }

  // An Ok's or an Err's value, a reference of its own; the Result is
  // released.
  private V CaseValue(V result, int caseIndex)
  {
    var type = (EnumTypeSymbol)result.Type;
    var value = LoadCaseValue(result, type, type.Definition.Cases[caseIndex], 0);
    Release(result);
    return value;
  }

  // An Err of another Result type holding the same error: the error taken
  // out of this one, which is released.
  private V Rewrapped(V result, TypeSymbol to, Span span)
  {
    if (to is not EnumTypeSymbol target || !IsResult(target))
    {
      Release(result);
      return Unsupported("passing on this error", span);
    }

    // An Err whose error type nothing tells (`Ok(1)?`) holds no value, since
    // no value has the type unknown, so it can't be here.
    if (result.Type is EnumTypeSymbol { TypeArguments: [_, var from] } && from == TypeSymbol.Unknown)
    {
      Terminate("unreachable");
      return V.Never;
    }

    var error = CaseValue(result, 1);
    return MakeCase(target, target.Definition.Cases[1], [Coerce(error, target.ValueTypes(target.Definition.Cases[1])[0], span)]);
  }

  // `result ?>> stage`: the stage with the Ok's value (its result wrapped in
  // an Ok, unless it is a Result itself), an Err passed on as it is.
  private V ResultPipe(V value, Expression stage, TypeSymbol type, Span span) =>
    Branch(IsOk(value), type,
      () =>
      {
        var ran = RunStage(CaseValue(value, 0), stage);
        if (IsDead(ran) || IsResult(ran.Type))
        {
          return ran;
        }

        var target = (EnumTypeSymbol)type;
        var ok = target.Definition.Cases[0];
        return MakeCase(target, ok, [Coerce(ran, target.ValueTypes(ok)[0], span)]);
      },
      () => Rewrapped(value, type, span),
      span);

  // `x?`: an Err (or none) returns from the function as it is; otherwise
  // its value.
  private V EmitTry(TryExpression e)
  {
    var value = EmitExpression(e.Operand);
    if (IsDead(value))
    {
      return V.Never;
    }

    var type = TypeOf(e) ?? value.Type;
    // in top-level code, which has no caller to give a failure to, an Err
    // or none stops the program with it
    if (_inMain && (IsResult(value.Type) || value.Type is OptionalTypeSymbol))
    {
      return Branch(IsResult(value.Type) ? IsOk(value) : IsPresent(value), type,
        () => IsResult(value.Type) ? CaseValue(value, 0) : Unwrap(value),
        () =>
        {
          var builder = Temp();
          Emit($"{builder} = call ptr @fors_builder_new()");
          WriteBytes(builder, Compiling.Compiler.TopLevelTry);
          if (IsResult(value.Type))
          {
            Write(builder, value);
          }
          else
          {
            WriteBytes(builder, "none");
          }

          var text = Temp();
          Emit($"{text} = call ptr @fors_builder_finish(ptr {builder})");
          FailWith(text, e.Span, value);
          return V.Never;
        },
        e.Span);
    }
    if (IsResult(value.Type))
    {
      return Branch(IsOk(value), type,
        () => CaseValue(value, 0),
        () =>
        {
          var error = Rewrapped(value, _returns, e.Span);
          if (!IsDead(error))
          {
            ReleaseScopesFrom(0);
            Terminate($"ret {Ir(_returns)} {error.Ir}");
          }

          return V.Never;
        },
        e.Span);
    }

    if (value.Type is OptionalTypeSymbol)
    {
      return Branch(IsPresent(value), type,
        () => Unwrap(value),
        () =>
        {
          ReleaseScopesFrom(0);
          Terminate(IsVoid(_returns) ? "ret void" : $"ret {Ir(_returns)} {Zero(_returns)}");
          return V.Never;
        },
        e.Span);
    }

    return value;
  }
}
