namespace Fors;

// A call as written, finished or not, to a native or to one of the
// program's own functions: every shape (one for a program's function),
// written out with the types the arguments so far give its type parameters,
// and the shape the first argument picks (0 when it picks none). Span is the
// name the function was called by.
public sealed record CallSite(Span Span, IReadOnlyList<CallSignature> Signatures, int ActiveSignature);

// One shape of a function written out, such as
// `fn get(entries: [string: int], key: string): int`, with where each
// parameter sits in it ([Start, End) offsets) and its documentation.
public sealed record CallSignature(string Label, IReadOnlyList<(int Start, int End)> Parameters, string Documentation);
