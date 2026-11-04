namespace Fors;

// What the type checker learned about a file's names, for the editor: the
// program's own names, and each call to a native with the types it used.
public sealed record AnalysisResult(
  IReadOnlyList<SymbolInfo> Symbols,
  IReadOnlyList<NativeCallInfo> NativeCalls,
  IReadOnlyList<CallSite> CallSites,
  IReadOnlyList<StageInfo> Stages);
