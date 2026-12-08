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

  // The pub names of each module the file uses whole, for completion after
  // `common.`: Prefix is the name the file uses for the module.
  public IReadOnlyList<ModuleMemberInfo> ModuleMembers { get; init; } = [];

  // The cases the file can use bare (its own, the prelude's and those a
  // `use` brought in), for completion.
  public IReadOnlyList<CaseInfo> Cases { get; init; } = [];

  // The enums the file can name bare, for completion.
  public IReadOnlyList<EnumInfo> Enums { get; init; } = [];

  // The type aliases the file can name without a module's name, each with
  // its declaration and the comments above it.
  public IReadOnlyList<EnumInfo> TypeAliases { get; init; } = [];

  // The file's top-level names in source order, for the editor's outline.
  public IReadOnlyList<OutlineItem> Outline { get; init; } = [];

  // The program's own modules the file loaded (its `use`s and theirs),
  // documented by their files' headers, and the folders above them as
  // namespaces, as Pipeline.Modules lists the standard library's.
  public IReadOnlyList<ModuleInfo> FileModules { get; init; } = [];

  // The names bound without a written type whose type isn't obvious, for
  // type hints after them.
  public IReadOnlyList<BindHint> BindHints { get; init; } = [];

  // What each name in the file is, in source order, for semantic highlighting.
  public IReadOnlyList<Highlight> Highlights { get; init; } = [];

  // The traits the file can name bare (its own, the prelude's and those a
  // `use` brought in), for completion.
  public IReadOnlyList<TraitInfo> Traits { get; init; } = [];

  // The traits' functions the file can call bare, for completion.
  public IReadOnlyList<TraitMemberInfo> TraitFunctions { get; init; } = [];

  // The file's own impls, for go-to-implementation.
  public IReadOnlyList<ImplementationInfo> Implementations { get; init; } = [];

  // Each call to a trait's function whose impl is known, and the function
  // it goes to: the impl's, or the trait's default body.
  public IReadOnlyList<ImplCallInfo> ImplCalls { get; init; } = [];

  // Each match whose value's type is known, for completion inside it.
  public IReadOnlyList<MatchInfo> Matches { get; init; } = [];
}

// A match: its span, its arms' bodies (an arm being typed has none yet), and
// the patterns its arms don't cover yet, as they are written (`Rect(_, _)`,
// `none`, `(true, false)`).
public sealed record MatchInfo(Span Span, IReadOnlyList<Span> Bodies, IReadOnlyList<string> Missing);

// `impl Show for Point`: Trait is the trait's name where it is declared,
// Type the impl's type as written, TraitFunctions where each of the trait's
// functions is, and Functions the function each name goes to for this impl
// (its own, or the trait's default body).
public sealed record ImplementationInfo(
  Span Trait,
  Span Type,
  IReadOnlyDictionary<string, Span> TraitFunctions,
  IReadOnlyDictionary<string, Span> Functions);

public sealed record ImplCallInfo(Span Call, Span Target);

// A trait by the name the file uses, Detail its declaration.
public sealed record TraitInfo(string Name, string Detail, string Documentation);

// A trait's function, Detail its signature in the trait.
public sealed record TraitMemberInfo(string Name, string Detail, string Documentation);

// A case by the name the file uses, Detail as hover shows it: `Circle(int): Shape`.
public sealed record CaseInfo(string Name, string Detail, string Documentation)
{
  // A case whose values have names (`Rect(width: int, height: int)`): them,
  // for completion when making one.
  public IReadOnlyList<FieldInfo> Values { get; init; } = [];
}

// An enum by the name the file uses, Detail its declaration.
public sealed record EnumInfo(string Name, string Detail, string Documentation);

// A module's pub function, value or struct, with what hover shows for it.
// Prefix is the name the file reaches it by (`common` after `use common`,
// empty when the file names no module whole), Module the module's path, for
// completion inside `use common.{`.
public sealed record ModuleMemberInfo(string Prefix, string Name, SymbolKind Kind, string Detail,
  string Documentation)
{
  public string Module { get; init; } = "";
}

public sealed record StructInfo(string Name, IReadOnlyList<FieldInfo> Fields);

// A field and its type as text; Detail is what hover shows, `x: int`.
public sealed record FieldInfo(string Name, string Type, string Detail);

// A local name (a parameter, or a name bound inside a block, a for or a then)
// with the span in which it can be used, for completion. Detail is what
// hover shows, such as `mut count: int`.
public sealed record LocalInfo(string Name, SymbolKind Kind, string Type, string Detail, Span Definition, Span Visible);
