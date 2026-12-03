using Fors.Checking;
using Fors.Syntax;

namespace Fors.Llvm;

// std.js, in a WebAssembly build: talking to the page. `std.js.call(name,
// text)` calls a JavaScript function the page registered (the runtime's
// fors_js_call, through the loader); `std.js.serve(initial, handle)` keeps
// a state and a handler in two globals of their own types, and defines
// the exported fors_js_receive, which the page calls with an event's text
// after main has returned: it runs the handler with the state, keeps the
// state it gives back, and returns its answer, a text the page reads and
// releases. A program that serves keeps its globals when main returns,
// since the handler may read them later.
internal sealed partial class LlvmEmitter
{
  // Whether the program serves the page (calls std.js.serve).
  private bool ServesPage => _servesPage ??= inputs.Natives.Values.Any(native =>
    native.Name == "serve" && inputs.Modules.GetValueOrDefault(native) == "std.js");

  private bool? _servesPage;

  // The state's type of the serve defined so far.
  private TypeSymbol? _servedState;

  private V? EmitJsBuiltin(string name, List<V> arguments, CallExpression e)
  {
    if (!name.StartsWith("std.js.", StringComparison.Ordinal))
    {
      return null;
    }

    if (!Wasm)
    {
      foreach (var argument in arguments)
      {
        Discard(argument);
      }

      diagnostics.Report("std.js only works in a WebAssembly build", e.Span,
        hint: "build with --target wasm; a program run natively or on the VM has no page to talk to");
      return V.Never;
    }

    switch (name, arguments)
    {
      case ("std.js.call", [var function, var text]):
      {
        var answer = Temp();
        Emit($"{answer} = call ptr @fors_js_call(ptr {function.Ir}, ptr {text.Ir})");
        Release(function);
        Release(text);
        return new V(answer, TypeSymbol.String);
      }
      case ("std.js.serve", [var initial, var handler]) when handler.Type is FunctionTypeSymbol
      {
        Parameters: [var state, _], ReturnType: TupleTypeSymbol { Elements: [_, _] } returns,
      } type:
      {
        if (_servedState is not null && _servedState != state)
        {
          diagnostics.Report("a program serves the page once", e.Span);
          return V.Never;
        }

        var stored = Coerce(initial, state, e.Span);
        if (IsDead(stored))
        {
          return V.Never;
        }

        DefineReceive(state, returns, type);
        // the globals take the state and the handler over
        Emit($"store {Ir(state)} {stored.Ir}, ptr @fors.js.state");
        Emit($"store ptr {handler.Ir}, ptr @fors.js.handler");
        return V.None;
      }
      default:
        return Unsupported(name, e.Span);
    }
  }

  // The state's and the handler's globals, and fors_js_receive.
  private void DefineReceive(TypeSymbol state, TypeSymbol returns, FunctionTypeSymbol type)
  {
    if (_servedState is not null)
    {
      return;
    }

    _servedState = state;
    _helpers.Append($"@fors.js.state = internal global {Ir(state)} zeroinitializer\n");
    _helpers.Append("@fors.js.handler = internal global ptr null\n\n");
    var saved = _f;
    _f = new Body { Checks = false, ReturnIr = "ptr" };
    var now = Temp();
    Emit($"{now} = load {Ir(state)}, ptr @fors.js.state");
    var handler = Temp();
    Emit($"{handler} = load ptr, ptr @fors.js.handler");
    var address = Temp();
    Emit($"{address} = getelementptr inbounds {ClosureIr}, ptr {handler}, i32 0, i32 1");
    var code = Temp();
    Emit($"{code} = load ptr, ptr {address}");
    // the handler owns the state and the text, and is lent its block
    var result = Temp();
    Emit($"{result} = call {Ir(returns)} {code}(ptr {handler}, {Ir(state)} {now}, ptr %text)");
    var next = Temp();
    Emit($"{next} = extractvalue {Ir(returns)} {result}, 0");
    Emit($"store {Ir(state)} {next}, ptr @fors.js.state");
    var answer = Temp();
    Emit($"{answer} = extractvalue {Ir(returns)} {result}, 1");
    Terminate($"ret ptr {answer}");
    _helpers.Append($"; std.js.serve's handler, for a {type}\ndefine ptr @fors_js_receive(ptr %text) {{\nentry:\n{BodyText()}}}\n\n");
    _f = saved;
  }
}
