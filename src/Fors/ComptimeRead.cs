namespace Fors;

// A path comptime code read while compiling: a file (its contents, or
// whether it is there), or a folder whose names it listed.
public sealed record ComptimeRead(bool IsFolder, string Path);
