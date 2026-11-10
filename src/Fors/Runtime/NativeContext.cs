namespace Fors.Runtime;

// ProjectFolder is the folder the program was compiled in: its project's
// (the folder of fors.project), or its main file's; null for a program
// compiled without a file, whose project paths start from the current folder.
internal readonly record struct NativeContext(TextWriter Output, TextWriter Debug, Span Call, string? ProjectFolder = null);
