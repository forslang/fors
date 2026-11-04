namespace Fors;

// Where a file comes from, which decides what it may contain: only the
// standard library may declare native functions. The caller knows the
// file's origin (the language server from its path, through
// Pipeline.IsStandardLibraryFile); once modules exist, the loader will.
public enum SourceKind
{
  Program,
  StandardLibrary,
}
