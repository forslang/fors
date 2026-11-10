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
}

public sealed record StructInfo(string Name, IReadOnlyList<FieldInfo> Fields);

// A field and its type as text; Detail is what hover shows, `x: int`.
public sealed record FieldInfo(string Name, string Type, string Detail);

// A local name (a parameter, or a name bound inside a block, a for or a then)
// with the span in which it can be used, for completion. Detail is what
// hover shows, such as `mut count: int`.
public sealed record LocalInfo(string Name, SymbolKind Kind, string Type, string Detail, Span Definition, Span Visible);
