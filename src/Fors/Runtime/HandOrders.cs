namespace Fors.Runtime;

// The orders programs write by hand (`impl Ordered for Card`), which the
// orders of values (Lists.Compare for `<` and sort, MapKeyComparer for map
// and set keys) ask about two values of one struct or enum. They are the
// running VM's, which can call the program's `compare`: it sets itself as
// the source here while it runs, on its own thread.
internal static class HandOrders
{
  [ThreadStatic]
  private static Func<Value, Value, int?>? _current;

  // Makes `orders` the source on this thread, giving the one before.
  public static Func<Value, Value, int?>? Use(Func<Value, Value, int?>? orders)
  {
    var previous = _current;
    _current = orders;
    return previous;
  }

  // The hand-written order of two values of one struct or enum, -1, 0 or
  // 1; null when there is none.
  public static int? Compare(Value a, Value b) => _current?.Invoke(a, b);
}
