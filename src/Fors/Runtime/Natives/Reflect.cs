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
    Native("kind", 1),
    Native("is_plain", 1),
    Native("is_optional", 1),
    Native("has_default", 1),
    Native("default", 1),
    Native("values", 1),
    Native("named", 1),
    Native("count", 1),
    Native("make", 2),
    Native("each_case", 3),
    Native("compile_error", 1),
    Native("call", 2),
    Native("returns", 1),
    Native("implements", 2),
    Native("arguments", 1),
  ];

  private static NativeFunctionObject Native(string name, int arity) =>
    new(name, arity, (_, _) => throw new RuntimeError($"std.reflect.{name} works only while compiling"), Module);
}
