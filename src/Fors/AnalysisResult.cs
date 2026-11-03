namespace Fors;

// What the type checker learned about a file's names, for the editor.
public sealed record AnalysisResult(IReadOnlyList<SymbolInfo> Symbols);
