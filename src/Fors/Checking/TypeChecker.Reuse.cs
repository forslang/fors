using System.Runtime.CompilerServices;
using Fors.Syntax;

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
//
// The file being edited writes into no module it uses: with ForkWrites,
// what it asks a module for goes into a fork of that module's checker,
// made for this check and thrown away after it (the compilers compile the
// fork), and an impl it registers on a module's trait is taken off again
// once the check is done (UndoTraitWrites). So the modules stay as they
// were checked, ready for the next keystroke.
internal partial class TypeChecker
{
  // The forks made for this check, by the checker each was made from,
  // shared by the main file's checker and the forks themselves (a fork's
  // copies may ask further modules for copies). Null without ForkWrites.
  private Dictionary<TypeChecker, TypeChecker>? _forks;

  // The impls the main file registered on modules' traits, in order.
  private List<(TraitDefinition Trait, object Key, ImplInfo Impl)>? _traitWrites;

  internal bool ForkWrites
  {
    init
    {
      _forks = value ? new Dictionary<TypeChecker, TypeChecker>(ReferenceEqualityComparer.Instance) : null;
      _traitWrites = value ? [] : null;
    }
  }

  // The modules' checkers written into this check, and the forks written
  // instead.
  internal IEnumerable<KeyValuePair<TypeChecker, TypeChecker>> Forks => _forks ?? [];

  // The checker to write into for `owner`: with ForkWrites a fork of it,
  // made once.
  private TypeChecker WriteInto(TypeChecker owner)
  {
    if (_forks is null || ReferenceEquals(owner, this) || _forks.ContainsValue(owner))
    {
      return owner;
    }

    if (!_forks.TryGetValue(owner, out var fork))
    {
      fork = owner.Fork(_diagnostics);
      fork._forks = _forks;
      _forks[owner] = fork;
    }

    return fork;
  }

  // Registers an impl on a trait, noting the write (see NoteWrite), or with
  // ForkWrites keeping it to be taken off again.
  private void AddImpl(TraitDefinition trait, object key, ImplInfo impl)
  {
    if (_traitWrites is not null && trait.Owner is { } owner && !ReferenceEquals(owner, this))
    {
      _traitWrites.Add((trait, key, impl));
    }
    else
    {
      trait.Owner?.NoteWrite(this);
    }

    trait.Add(key, impl);
  }

  // Takes the impls this check registered on modules' traits off again,
  // the last first, so the traits are as they were.
  internal void UndoTraitWrites()
  {
    if (_traitWrites is null)
    {
      return;
    }

    for (var i = _traitWrites.Count - 1; i >= 0; i--)
    {
      var (trait, key, impl) = _traitWrites[i];
      trait.Remove(key, impl);
    }

    _traitWrites.Clear();
  }

  // A copy of this checker that shares nothing it changes: every table is
  // its own, so writing into the fork leaves this checker as it was. What
  // the tables hold (types, nodes, variables) never changes, so it is
  // shared. ModuleCacheTests checks no table is missed.
  internal TypeChecker Fork(DiagnosticBag diagnostics)
  {
    var fork = (TypeChecker)MemberwiseClone();
    fork._diagnostics = diagnostics;
    fork.Frozen = false;
    fork._typeAliasTable = Retable(_typeAliasTable, fork.StructFound);
    fork._enumTableField = Retable(_enumTableField, fork.StructFound);
    fork._structTable = Retable(_structTable, fork.StructFound);
    fork._comptimeReached = Copy(_comptimeReached);
    fork._concreteTypes = Copy(_concreteTypes);
    fork._inferredReturns = _inferredReturns is null ? null : [.. _inferredReturns];
    fork._preludeEnumTable = Copy(_preludeEnumTable)!;
    fork._assignedInFunctions = Copy(_assignedInFunctions);
    fork._invalidated = Copy(_invalidated);
    fork._constraints = _constraints.ToDictionary(p => p.Key, p => (List<(TraitDefinition, string)>)[.. p.Value]);

    Own(ref Unsafe.AsRef(in fork._comptimeGlobals));
    Own(ref Unsafe.AsRef(in fork._comptimeExpressions));
    Own(ref Unsafe.AsRef(in fork._comptimeSeen));
    Own(ref Unsafe.AsRef(in fork._matches));
    OwnSets(ref Unsafe.AsRef(in fork._comptimeReaches));
    OwnLists(ref Unsafe.AsRef(in fork._globalReads));
    Own(ref Unsafe.AsRef(in fork._comptimeFunctions));
    Unsafe.AsRef(in fork._comptimeCalls) = [.. _comptimeCalls.Select(c => c with { Bindings = new(c.Bindings) })];
    Own(ref Unsafe.AsRef(in fork._copyUses));
    Own(ref Unsafe.AsRef(in fork._copies));
    Own(ref Unsafe.AsRef(in fork._copyValueKeys));
    Own(ref Unsafe.AsRef(in fork._askedAt));
    Own(ref Unsafe.AsRef(in fork._askedFrom));
    Unsafe.AsRef(in fork._copiesToCheck) = [.. _copiesToCheck.Select(c => c with { Types = new(c.Types) })];
    Own(ref Unsafe.AsRef(in fork._copyCalls));
    Own(ref Unsafe.AsRef(in fork._emptied));
    Own(ref Unsafe.AsRef(in fork._inPlace));
    Own(ref Unsafe.AsRef(in fork._reflectingDefaults));
    Own(ref Unsafe.AsRef(in fork._ownersToFinish));
    Own(ref Unsafe.AsRef(in fork._implCopies));
    Own(ref Unsafe.AsRef(in fork._implCopySites));
    Own(ref Unsafe.AsRef(in fork._implCopyConditions));
    Own(ref Unsafe.AsRef(in fork._symbols));
    Own(ref Unsafe.AsRef(in fork._nativeCalls));
    Own(ref Unsafe.AsRef(in fork._nativeNames));
    Own(ref Unsafe.AsRef(in fork._nativeCallSites));
    Own(ref Unsafe.AsRef(in fork._functionCallSites));
    Own(ref Unsafe.AsRef(in fork._functionCalls));
    Own(ref Unsafe.AsRef(in fork._stages));
    Own(ref Unsafe.AsRef(in fork._binds));
    Own(ref Unsafe.AsRef(in fork._moduleNatives));
    Own(ref Unsafe.AsRef(in fork._publicValues));
    Own(ref Unsafe.AsRef(in fork._moduleAliases));
    Unsafe.AsRef(in fork._scopes) = [.. _scopes.Select(s => new Dictionary<string, Variable>(s, s.Comparer))];
    Own(ref Unsafe.AsRef(in fork._scopeEnds));
    Own(ref Unsafe.AsRef(in fork._locals));
    Own(ref Unsafe.AsRef(in fork._warnings));
    Own(ref Unsafe.AsRef(in fork._declared));
    Own(ref Unsafe.AsRef(in fork._reads));
    Own(ref Unsafe.AsRef(in fork._writes));
    Own(ref Unsafe.AsRef(in fork._useNames));
    Own(ref Unsafe.AsRef(in fork._usedUseNames));
    Own(ref Unsafe.AsRef(in fork._topLevelFunctions));
    OwnSets(ref Unsafe.AsRef(in fork._functionReads));
    Own(ref Unsafe.AsRef(in fork._expressionTypes));
    Own(ref Unsafe.AsRef(in fork._functionSignatures));
    Own(ref Unsafe.AsRef(in fork._localFunctionSignatures));
    Own(ref Unsafe.AsRef(in fork._nativeTargets));
    Own(ref Unsafe.AsRef(in fork._nativeValues));
    Own(ref Unsafe.AsRef(in fork._genericFunctionValues));
    Own(ref Unsafe.AsRef(in fork._functionTargets));
    Unsafe.AsRef(in fork._pipedValueTypes) = new Stack<TypeSymbol>(_pipedValueTypes.Reverse());
    Unsafe.AsRef(in fork._loopBreaks) =
      new Stack<List<(TypeSymbol Type, Span Span)>?>(_loopBreaks.Reverse().Select(b => b is null ? null : new List<(TypeSymbol Type, Span Span)>(b)));
    Own(ref Unsafe.AsRef(in fork._seqLoops));
    Own(ref Unsafe.AsRef(in fork._openRanges));
    Own(ref Unsafe.AsRef(in fork._rangeLists));
    Own(ref Unsafe.AsRef(in fork._forValues));
    Own(ref Unsafe.AsRef(in fork._listsFromFor));
    Unsafe.AsRef(in fork._declaredLocalFunctions) = _declaredLocalFunctions.ToDictionary(p => p.Key,
      p => (p.Value.Item1, new HashSet<string>(p.Value.Item2)), _declaredLocalFunctions.Comparer);
    Own(ref Unsafe.AsRef(in fork._caseTable));
    Own(ref Unsafe.AsRef(in fork._caseUseNames));
    Own(ref Unsafe.AsRef(in fork._replacedBuiltins));
    Own(ref Unsafe.AsRef(in fork._resultOperators));
    OwnLists(ref Unsafe.AsRef(in fork._alternateNames));
    Own(ref Unsafe.AsRef(in fork._holes));
    Own(ref Unsafe.AsRef(in fork._optionalHoles));
    Own(ref Unsafe.AsRef(in fork._optionalOfHole));
    Own(ref Unsafe.AsRef(in fork._pendingFallbacks));
    Unsafe.AsRef(in fork._conditionAliases) = _conditionAliases.ToDictionary(p => p.Key,
      p => ((List<(string, Variable)>)[.. p.Value.Item1], (List<(string, Variable)>)[.. p.Value.Item2]),
      _conditionAliases.Comparer);
    Own(ref Unsafe.AsRef(in fork._ifEnds));
    Own(ref Unsafe.AsRef(in fork._fieldTypes));
    fork.WrittenBy = new HashSet<TypeChecker>(WrittenBy, ReferenceEqualityComparer.Instance);
    Own(ref Unsafe.AsRef(in fork._structUseNames));
    Own(ref Unsafe.AsRef(in fork._pendingDefaults));
    Own(ref Unsafe.AsRef(in fork._taskStarts));
    Own(ref Unsafe.AsRef(in fork._traits));
    OwnLists(ref Unsafe.AsRef(in fork._functionConstraints));
    Own(ref Unsafe.AsRef(in fork._traitTargets));
    Own(ref Unsafe.AsRef(in fork._traitDictionaries));
    Own(ref Unsafe.AsRef(in fork._traitCalls));
    Own(ref Unsafe.AsRef(in fork._implFunctions));
    Own(ref Unsafe.AsRef(in fork._defaultImplFunctions));
    Own(ref Unsafe.AsRef(in fork._defaultCalls));
    Own(ref Unsafe.AsRef(in fork._fileImpls));
    Unsafe.AsRef(in fork._implConditions) = _implConditions.ToDictionary(p => p.Key,
      p => ((IReadOnlySet<string>)new HashSet<string>(p.Value.Names),
        (List<(string, TraitDefinition, string)>)[.. p.Value.Conditions]), _implConditions.Comparer);
    Own(ref Unsafe.AsRef(in fork._implSelfTypes));
    Own(ref Unsafe.AsRef(in fork._handOrders));
    Own(ref Unsafe.AsRef(in fork._handOrderFunctions));
    Unsafe.AsRef(in fork._pendingDictionaries) = _pendingDictionaries.ToDictionary(p => p.Key,
      p => p.Value with
      {
        Item2 = [.. p.Value.Item2],
        Item4 = p.Value.Item4.ToDictionary(c => c.Key, c => (List<(TraitDefinition, string)>)[.. c.Value]),
      }, _pendingDictionaries.Comparer);
    return fork;
  }

  private static TypeTable<T>? Retable<T>(TypeTable<T>? table, Action<string> found)
  {
    if (table is null)
    {
      return null;
    }

    var copy = new TypeTable<T>(found);
    foreach (var (name, value) in table)
    {
      copy[name] = value;
    }

    return copy;
  }

  private static HashSet<T>? Copy<T>(HashSet<T>? set) => set is null ? null : new HashSet<T>(set, set.Comparer);

  private static Dictionary<TKey, TValue>? Copy<TKey, TValue>(Dictionary<TKey, TValue>? map) where TKey : notnull =>
    map is null ? null : new Dictionary<TKey, TValue>(map, map.Comparer);

  private static void Own<T>(ref List<T> list) => list = [.. list];

  private static void Own<T>(ref HashSet<T> set) => set = new HashSet<T>(set, set.Comparer);

  private static void Own<TKey, TValue>(ref Dictionary<TKey, TValue> map) where TKey : notnull =>
    map = new Dictionary<TKey, TValue>(map, map.Comparer);

  private static void OwnLists<TKey, T>(ref Dictionary<TKey, List<T>> map) where TKey : notnull =>
    map = map.ToDictionary(p => p.Key, p => (List<T>)[.. p.Value], map.Comparer);

  private static void OwnSets<TKey, T>(ref Dictionary<TKey, HashSet<T>> map) where TKey : notnull =>
    map = map.ToDictionary(p => p.Key, p => new HashSet<T>(p.Value, p.Value.Comparer), map.Comparer);

  // The module this checker checks (its path in `use`), null for the main
  // file.
  internal string? ModulePath { get; init; }

  // Set while this checker is used again for a later check: nothing may
  // write into it.
  internal bool Frozen { get; set; }

  // The modules' checkers that wrote into this module after it was
  // checked, and whether the main file did.
  internal HashSet<TypeChecker> WrittenBy { get; private set; } = new(ReferenceEqualityComparer.Instance);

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
