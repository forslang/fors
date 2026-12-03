namespace Fors.Runtime.Natives;

// std.js: talking to the page, which only a WebAssembly build has (see
// Llvm/LlvmEmitter.Js.cs); on the VM both are runtime errors.
internal static class Js
{
  private const string Module = Modules.Js;

  internal const string NoPage =
    "std.js only works in a WebAssembly build (fors build --target wasm): here there is no page to talk to";

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    new("call", 2, (_, _) => throw new RuntimeError(NoPage), Module),
    new("serve", 2, (_, _) => throw new RuntimeError(NoPage), Module),
  ];
}
