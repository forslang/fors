namespace Fors;

// A call to a native as written, finished or not: every shape, with the
// types the arguments so far give its type parameters, and the shape the
// first argument picks (0 when it picks none). Span is the native's name.
public sealed record NativeCallSite(Span Span, IReadOnlyList<NativeSignature> Signatures, int ActiveSignature);

// One shape of a native written out with types, such as
// `fn get(entries: [string: int], key: string): int`, with where each
// parameter sits in it ([Start, End) offsets) and that shape's documentation.
public sealed record NativeSignature(string Label, IReadOnlyList<(int Start, int End)> Parameters, string Documentation);
