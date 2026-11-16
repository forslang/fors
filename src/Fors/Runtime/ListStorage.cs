namespace Fors.Runtime;

// The items of a list, shared by lists that are parts of one another: an
// append gives the old list's items plus more, and a slice a part of them. A
// list value is this storage, where it starts in it and its own length;
// Items may hold more after its end, and Used says how much of Items is
// filled.
//
// Lists never change, so sharing is only safe because an append writes
// past every list's end: it writes in place only when the list ends at
// Used, so nobody has written there yet, and every other list keeps its own
// end and never sees the new items. Any other append copies. Items before
// Used are never written again. (With several VM threads, the check and the
// update of Used would need to be one atomic step.)
internal sealed class ListStorage(Value[] items, int used)
{
  public Value[] Items { get; } = items;

  public int Used { get; set; } = used;
}
