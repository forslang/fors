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
  private readonly Dictionary<FunctionDeclaration, int> _declarationIds = new(ReferenceEqualityComparer.Instance);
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

    foreach (var parameter in declaration.TypeParameters)
    {
      bindings.TryAdd(parameter.Name, TypeSymbol.Unknown);
    }

    if (!_declarationIds.TryGetValue(declaration, out var id))
    {
      id = _declarationIds.Count;
      _declarationIds[declaration] = id;
    }

    var key = $"{id}[{string.Join(", ", declaration.TypeParameters.Select(p => bindings[p.Name]))}]";
    if (!_instances.TryGetValue(key, out var function))
    {
      var type = (FunctionTypeSymbol)TypeSymbol.Substitute(signature, bindings);
      function = new Function($"@fors.{Mangle(name)}.{_instances.Count}", type);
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
    var block = $"@closure.{Mangle(name)}";
    if (_made.Add(block))
    {
      var parameters = function.Type.Parameters.Select((p, i) => $"{Ir(p)} %a{i}").ToList();
      var returns = ReturnIr(function.Type.ReturnType);
      var passed = string.Join(", ", parameters);
      var call = $"call {returns} {function.Symbol}({passed})";
      var body = returns == "void" ? $"  {call}\n  ret void\n" : $"  %r = {call}\n  ret {returns} %r\n";
      _lambdas.Append($"define internal {returns} {block}.code({string.Join(", ", ["ptr %env", .. parameters])}) {{\n"
                      + $"entry:\n{body}}}\n\n");
      var (nameText, _) = (Text(name), 0);
      _globalDefinitions.Append($"{block} = internal global {ClosureIr} "
                                + $"{{ i64 -1, ptr {block}.code, ptr null, ptr {nameText} }}\n");
    }

    return new V(block, function.Type);
  }

  // `fn(x) { … }`: its code written as a function of its own, and a new
  // block holding the locals it uses.
  private V EmitLambda(LambdaExpression e) =>
    TypeOf(e) is FunctionTypeSymbol type
      ? EmitClosure(e.Parameters, e.Body, type, self: null)
      : Unsupported("this lambda", e.Span);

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

    var captured = TypeChecker.Descendants(e.Body).OfType<NameExpression>().Select(n => n.Name)
      .Where(n => !parameters.Contains(n)).Distinct()
      .Select(n => (Name: n, Variable: LookupLocal(n))).Where(c => c.Variable is not null)
      .Select(c => (c.Name, Variable: c.Variable!)).ToList();

    var id = _next++;
    var code = $"@lambda.{id}";
    var fields = string.Concat(captured.Select(c => $", {Ir(c.Variable.Type)}"));
    var blockIr = $"{{ i64, ptr, ptr, ptr{fields} }}";
    var size = Layout([TypeSymbol.Int, TypeSymbol.Int, TypeSymbol.Int, TypeSymbol.Int,
      .. captured.Select(c => c.Variable.Type)]).Size;

    var saved = SaveState();
    StartFunction(inMain: false, type.ReturnType);
    var incoming = new List<string> { "ptr %env" };
    for (var i = 0; i < e.Parameters.Count; i++)
    {
      var parameterType = type.Parameters[i];
      var name = $"%p.{i}";
      incoming.Add($"{Ir(parameterType)} {name}");
      Store(Local(e.Parameters[i].Name, parameterType, owned: false), new V(name, parameterType));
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

    var body = EmitBlock(e.Body, used: !IsVoid(type.ReturnType));
    FinishBody(body, type.ReturnType, e.Body.Span);
    var functionText = _f;
    _lambdas.Append($"define internal {ReturnIr(type.ReturnType)} {code}({string.Join(", ", incoming)}) {{\n"
                    + $"entry:\n{functionText.Allocas}{functionText.Code}}}\n\n");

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
    _lambdas.Append($"define internal void {code}.release(ptr %o) {{\nentry:\n{_f.Allocas}{_f.Code}}}\n\n");
    RestoreState(saved);

    // the block, made where the lambda stands
    var block = Temp();
    Emit($"{block} = call ptr @fors_alloc(i64 {size})");
    Emit($"store i64 1, ptr {block}");
    StoreField(blockIr, block, 1, "ptr", code);
    StoreField(blockIr, block, 2, "ptr", $"{code}.release");
    StoreField(blockIr, block, 3, "ptr", Text(self ?? "lambda"));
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
  private V CallValue(V callee, IReadOnlyList<V> arguments, CallExpression e)
  {
    var type = (FunctionTypeSymbol)callee.Type;
    var passed = new List<V>();
    for (var i = 0; i < arguments.Count; i++)
    {
      var converted = Coerce(arguments[i], type.Parameters[i], e.Arguments[i].Span);
      if (IsDead(converted))
      {
        return V.Never;
      }

      passed.Add(converted);
    }

    var address = Temp();
    Emit($"{address} = getelementptr inbounds {ClosureIr}, ptr {callee.Ir}, i32 0, i32 1");
    var code = Temp();
    Emit($"{code} = load ptr, ptr {address}");
    var list = string.Join(", ", [$"ptr {callee.Ir}", .. passed.Select(a => $"{Ir(a.Type)} {a.Ir}")]);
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

    foreach (var argument in passed)
    {
      Discard(argument);
    }

    Release(callee);
    return result;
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
      var release = Temp();
      Emit($"{release} = load ptr, ptr {address}");
      Emit($"call void {release}(ptr %o)");
      Terminate($"br label %{done}");
      StartBlock(done);
      Terminate("ret void");
    });

  // Writing a function the way the VM shows one: `<fn name>`.
  private void WriteFunction(string builder, V value)
  {
    WriteBytes(builder, "<fn ");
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
    TypeSymbol Returns);

  private FunctionState SaveState()
  {
    var state = new FunctionState(_f, _scopes, _owned, _loops, _piped, _inMain, _blockDepth, _returns);
    _scopes = [];
    _owned = [];
    _loops = new Stack<Loop>();
    _piped = new Stack<Variable>();
    return state;
  }

  private void RestoreState(FunctionState state)
  {
    (_f, _scopes, _owned, _loops, _piped, _inMain, _blockDepth, _returns) = (state.Body, state.Scopes, state.Owned,
      state.Loops, state.Piped, state.InMain, state.BlockDepth, state.Returns);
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
      DictionaryTarget dictionary when _bindings.TryGetValue(dictionary.TypeParameter, out var type)
                                       && inputs.Traits.TryGetValue(dictionary.Trait, out var trait)
                                       && TypeChecker.FindImpl(trait, type) is { } found =>
        found.Functions[dictionary.Index],
      _ => null,
    };
    return function is not null && signatures.ContainsKey(function) ? function : null;
  }

  // A struct's or enum's order written by hand (`impl Ordered for Card`):
  // its `compare` function, or null.
  private FunctionDeclaration? HandOrder(TypeSymbol type) =>
    type is StructTypeSymbol { Definition.HandOrdered: true } or EnumTypeSymbol { Definition.HandOrdered: true }
    && inputs.Traits.TryGetValue("Ordered", out var ordered) && TypeChecker.FindImpl(ordered, type) is { } impl
    && impl.Functions is [{ } compare] && signatures.ContainsKey(compare)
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
    if (_inMain)
    {
      return Unsupported("'?' outside a function", e.Span);
    }

    var value = EmitExpression(e.Operand);
    if (IsDead(value))
    {
      return V.Never;
    }

    var type = TypeOf(e) ?? value.Type;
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
