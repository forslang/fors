namespace Fors.Runtime;

// The items of a list, shared by lists that are the start of one another,
// as an append gives the old list's items plus more. A list value is this
// storage and its own length; Items may hold more after that length, and
// Used says how much of Items is filled.
//
// Lists never change, so sharing is only safe because an append writes
// past every list's length: it writes in place only when the list's length
// equals Used, so nobody has written there yet, and every older list keeps
// its shorter length and never sees the new items. Any other append copies.
// Items before Used are never written again. (With several VM threads, the
// check and the update of Used would need to be one atomic step.)
internal sealed class ListStorage(Value[] items, int used)
{
  public Value[] Items { get; } = items;

  public int Used { get; set; } = used;
}
