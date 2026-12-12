using Fors.Checking;
using Fors.Syntax;

namespace Fors.Llvm;

// std.panics.recover natively, with an error flag rather than unwinding
// (decided 2026-11-23): while a recover runs its work, a runtime error
// (fors_fail) keeps the error, sets the runtime's `fors_failing` and
// returns. In a program that uses recover, each call that can reach the
// program's code is followed by a check of the flag; when it is set, the
// function goes to its unwind block, which releases every value its
// variables own and returns zero, and its caller's check does the same, up
// to the recover, which takes the error. For that, every variable that
// owns a value is empty (zero) until it is given one and again once it is
// released. Values being worked out when the error comes (an argument
// before a failing one, a text half built) are not released: the same gap
// as for a `break` in the middle of an expression. A program that doesn't
// use recover is compiled exactly as before.
internal sealed partial class LlvmEmitter
{
  private bool? _recovering;

  // Whether the program (or a module or standard module it uses) calls
  // std.system.recover.
  // A program that runs tasks is compiled the same way: a task's failure
  // unwinds it to where it started, and a cancelled task unwinds from its
  // waiting point.
  private bool Recovering => _recovering ??= UsesTasks || inputs.Natives.Values.Any(native =>
    native.Name == "recover" && inputs.Modules.GetValueOrDefault(native) == "std.system");

  // After a call that can reach the program's code: to the unwind block
  // when a runtime error is on its way to a recover, releasing first what
  // the call gave back (a runtime function's new list; a Fors function gives
  // zero then).
  private void CheckFailing(params V[] given)
  {
    if (!_f.Checks || _f.Terminated)
    {
      return;
    }

    var flag = Temp();
    Emit($"{flag} = load i8, ptr @fors_failing");
    var failing = Temp();
    Emit($"{failing} = icmp ne i8 {flag}, 0");
    var goOn = NewLabel("ok");
    _f.Unwinds = true;
    if (given.Length == 0)
    {
      Terminate($"br i1 {failing}, label %{UnwindLabel}, label %{goOn}");
    }
    else
    {
      var release = NewLabel("failing");
      Terminate($"br i1 {failing}, label %{release}, label %{goOn}");
      StartBlock(release);
      foreach (var value in given)
      {
        Release(value);
      }

      Terminate($"br label %{UnwindLabel}");
    }

    StartBlock(goOn);
  }

  private const string UnwindLabel = "fors.unwind";

  // After a call to fors_fail: inside a recover it returns, and the function
  // unwinds, releasing first the values the failing code held; elsewhere it
  // never returns.
  private void AfterFail(IReadOnlyList<V> holding)
  {
    if (_f.Checks)
    {
      foreach (var value in holding)
      {
        Release(value);
      }

      _f.Unwinds = true;
      Terminate($"br label %{UnwindLabel}");
    }
    else
    {
      Terminate("unreachable");
    }
  }

  // The function's body as written, then its unwind block if a check uses
  // it: every variable's value released (each is empty or owns one), and
  // zero returned.
  private string BodyText()
  {
    if (_f.Unwinds)
    {
      _f.Checks = false;
      _f.Terminated = true;
      StartBlock(UnwindLabel);
      foreach (var variable in _f.Owned)
      {
        ReleaseVariable(variable);
      }

      // the type without its attributes: a helper returning `zeroext i1`
      // returns an `i1`
      var returned = _f.ReturnIr;
      foreach (var attribute in (string[])["zeroext ", "signext "])
      {
        if (returned.StartsWith(attribute, StringComparison.Ordinal))
        {
          returned = returned[attribute.Length..];
        }
      }

      Terminate(returned == "void" ? "ret void" : $"ret {returned} zeroinitializer");
      _f.Unwinds = false;
    }

    return $"{_f.Allocas}{_f.Code}";
  }

  // std.system.recover: the work called with the flag's checks off around
  // it, then the runtime asked whether it stopped with an error, which
  // becomes the Result's Err (message, file, line, column); the program's
  // place in the standard library is put back as it was, since an error
  // skips the code that would.
  private V EmitRecover(V work, TypeSymbol? resultType, CallExpression e)
  {
    if (resultType is not EnumTypeSymbol result || !IsResult(result) || work.Type is not FunctionTypeSymbol type)
    {
      return Unsupported("this recover", e.Span);
    }

    var saved = new string[AtGlobals.Length];
    for (var i = 0; i < AtGlobals.Length; i++)
    {
      saved[i] = Temp();
      Emit($"{saved[i]} = load i64, ptr {AtGlobals[i]}");
    }

    Emit("call void @fors_recover_enter()");
    var checks = _f.Checks;
    _f.Checks = false;
    var value = CallCode(code: null, work, type, [], e, releaseBlock: true);
    _f.Checks = checks;

    var message = Alloca("ptr", "panic.message");
    var file = Alloca("ptr", "panic.file");
    var line = Alloca("i64", "panic.line");
    var column = Alloca("i64", "panic.column");
    var failed = Temp();
    Emit($"{failed} = call zeroext i1 @fors_recover_leave(ptr {message}, ptr {file}, ptr {line}, ptr {column})");
    for (var i = 0; i < AtGlobals.Length; i++)
    {
      Emit($"store i64 {saved[i]}, ptr {AtGlobals[i]}");
    }

    var ok = result.Definition.Cases[0];
    var err = result.Definition.Cases[1];
    var panicType = new TupleTypeSymbol([TypeSymbol.String, TypeSymbol.String, TypeSymbol.Int, TypeSymbol.Int]);
    return Branch(failed, result, () =>
    {
      // the work gave nothing (it returned zero), so nothing to release
      var parts = new[] { ("ptr", message), ("ptr", file), ("i64", line), ("i64", column) };
      var tuple = "zeroinitializer";
      for (var i = 0; i < parts.Length; i++)
      {
        var (ir, slot) = parts[i];
        var loaded = Temp();
        Emit($"{loaded} = load {ir}, ptr {slot}");
        var next = Temp();
        Emit($"{next} = insertvalue {Ir(panicType)} {tuple}, {ir} {loaded}, {i}");
        tuple = next;
      }

      return MakeCase(result, err, [Coerce(new V(tuple, panicType), result.ValueTypes(err)[0], e.Span)]);
    }, () => MakeCase(result, ok, [Coerce(value, result.ValueTypes(ok)[0], e.Span)]), e.Span);
  }
}
