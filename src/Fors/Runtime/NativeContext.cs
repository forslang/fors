namespace Fors.Runtime;

internal readonly record struct NativeContext(TextWriter Output, TextWriter Debug, Span Call);
