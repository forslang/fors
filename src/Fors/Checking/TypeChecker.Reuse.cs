namespace Fors.Checking;

// Checking a module again only when it changed (the editor checks a file and
// everything it uses on every keystroke). A module checked once can be used
// again as it stands, as long as nothing checked after it writes into it:
// a file implementing one of its traits registers the impl on the trait,
// and a file deriving one of its traits, or calling a function of it that
// reads its types while compiling, has it make copies for the file's
// types. So each checker notes which files wrote into it, and a module
// kept for reuse is frozen: a write into it stops the check
// (ModuleReuseConflict), which then checks that module afresh.
internal partial class TypeChecker
{
  // The module this checker checks (its path in `use`), null for the main
  // file.
  internal string? ModulePath { get; init; }

  // Set while this checker is used again for a later check: nothing may
  // write into it.
  internal bool Frozen { get; set; }

  // The modules' checkers that wrote into this module after it was
  // checked, and whether the main file did.
  internal HashSet<TypeChecker> WrittenBy { get; } = new(ReferenceEqualityComparer.Instance);

  internal bool WrittenByMain { get; private set; }

  // Before `writer` writes into this module (an impl on its trait, copies
  // it makes for writer's types).
  internal void NoteWrite(TypeChecker writer)
  {
    if (ReferenceEquals(writer, this))
    {
      return;
    }

    if (Frozen)
    {
      throw new ModuleReuseConflict(ModulePath ?? "");
    }

    if (writer.ModulePath is null)
    {
      WrittenByMain = true;
    }
    else
    {
      WrittenBy.Add(writer);
    }
  }
}

// A module kept from an earlier check would be written into: it has to be
// checked afresh.
internal sealed class ModuleReuseConflict(string module) : Exception($"{module} would be written into")
{
  public string Module { get; } = module;
}
