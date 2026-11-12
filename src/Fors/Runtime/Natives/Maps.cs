namespace Fors.Runtime.Natives;

internal static class Maps
{
  private const string Module = Modules.Maps;

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    Native("keys", 1, (_, arguments) =>
    {
      var map = arguments[0].AsMap;
      return Value.List([.. map.Keys]);
    }),

    Native("values", 1, (_, arguments) =>
    {
      var map = arguments[0].AsMap;
      return Value.List([.. map.Values]);
    }),

    Native("entries", 1, (_, arguments) =>
    {
      var map = arguments[0].AsMap;
      var pairs = map.Select(entry => Value.Tuple([entry.Key, entry.Value]));
      return Value.List([.. pairs]);
    }),
  ];

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation)
  {
    return new NativeFunctionObject(name, arity, implementation, Module);
  }
}
