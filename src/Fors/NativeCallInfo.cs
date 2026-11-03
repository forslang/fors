namespace Fors;

// A call to a native, at the name it was called by: the shape it used with
// the types its arguments gave (Detail, a line of code) and that shape's
// documentation from the standard library's files.
public sealed record NativeCallInfo(Span Span, string Detail, string Documentation);
