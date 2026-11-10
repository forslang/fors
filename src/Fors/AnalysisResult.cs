namespace Fors;

// What the type checker learned about a file's names, for the editor: the
// program's own names, and each call to a native with the types it used.
public sealed record AnalysisResult(
  IReadOnlyList<SymbolInfo> Symbols,
  IReadOnlyList<NativeCallInfo> NativeCalls,
  IReadOnlyList<CallSite> CallSites,
  IReadOnlyList<StageInfo> Stages,
  IReadOnlyList<LocalInfo> Locals)
{
  // The program's structs and their fields, for completion after `p.`.
  public IReadOnlyList<StructInfo> Structs { get; init; } = [];

  // The pub names of each module the file uses whole, for completion after
  // `common.`: Prefix is the name the file uses for the module.
  public IReadOnlyList<ModuleMemberInfo> ModuleMembers { get; init; } = [];
}

// A module's pub function, value or struct, with what hover shows for it.
public sealed record ModuleMemberInfo(string Prefix, string Name, SymbolKind Kind, string Detail,
  string Documentation);

public sealed record StructInfo(string Name, IReadOnlyList<FieldInfo> Fields);

// A field and its type as text; Detail is what hover shows, `x: int`.
public sealed record FieldInfo(string Name, string Type, string Detail);

// A local name (a parameter, or a name bound inside a block, a for or a then)
// with the span in which it can be used, for completion. Detail is what
// hover shows, such as `mut count: int`.
public sealed record LocalInfo(string Name, SymbolKind Kind, string Type, string Detail, Span Definition, Span Visible);
