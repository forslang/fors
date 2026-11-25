namespace Fors.Runtime.Natives;

// std.reflect: reading types while compiling. Its calls are worked out in
// the copy of a function made for a type (see Checking.ComptimeExpander),
// so these bodies are never reached; the checker reports a call anywhere
// else.
internal static class Reflect
{
  private const string Module = Modules.Reflect;

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    Native("fields", 1),
    Native("name", 1),
    Native("has", 2),
    Native("attribute", 2),
    Native("get", 2),
    Native("cases", 1),
    Native("parameters", 1),
  ];

  private static NativeFunctionObject Native(string name, int arity) =>
    new(name, arity, (_, _) => throw new RuntimeError($"std.reflect.{name} works only while compiling"), Module);
}
