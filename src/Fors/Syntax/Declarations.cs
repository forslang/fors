namespace Fors.Syntax;

// `@Range(min: 13)` or `@NotBlank`, written before a declaration (a field,
// a struct, a function, a parameter …): a value of the struct it names,
// holding only values, for code that runs while compiling to read (see
// std.reflect). It does nothing by itself.
public sealed record AttributeNode(string Name, Span NameSpan, IReadOnlyList<Expression> Arguments, Span Span);

public sealed record ParameterDeclaration(string Name, TypeNode Type, Span Span)
{
  // `@Range(min: 13)` written before it: struct values for code to read
  // while compiling (see Attribute).
  public IReadOnlyList<AttributeNode> Attributes { get; init; } = [];

  // `fn((id, count)) { … }`: a tuple taken apart as it comes in. The
  // parameter then has a hidden name (HiddenPrefix, which no program can
  // write), and the body starts by binding the pattern to it (a
  // TupleBindStatement marked FromParameter), so everything after the
  // parser sees an ordinary parameter and bind.
  public TuplePattern? Pattern { get; init; }

  public const string HiddenPrefix = "·";

  // `comptime handler: F`: the function is copied for each call with the
  // value given here (a literal or a function's name), which its body can
  // read while compiling, as it reads its type parameters
  // (`std.reflect.parameters(handler)`, an `if` on `pattern`).
  public bool IsComptime { get; init; }

  // Where `comptime` is written, for messages.
  public Span? ComptimeSpan { get; init; }

  // How messages name it: its name, or its pattern as written.
  public string Shown => Pattern is null ? Name : Written(Pattern);

  private static string Written(Pattern pattern) => pattern switch
  {
    TuplePattern tuple => $"({string.Join(", ", tuple.Elements.Select(Written))})",
    BindingPattern binding => binding.Name,
    _ => "_",
  };
}

// `T`, or `T: Show + Ordered`: the traits a type given for it must have.
public sealed record TypeParameter(string Name, Span Span)
{
  public IReadOnlyList<NamedType> Constraints { get; init; } = [];
}

public sealed record FunctionDeclaration(
  string Name,
  Span NameSpan,
  IReadOnlyList<TypeParameter> TypeParameters,
  IReadOnlyList<ParameterDeclaration> Parameters,
  TypeNode? ReturnType,
  BlockExpression Body,
  Span Span)
{
  // `@Range(min: 13)` written before it: struct values for code to read
  // while compiling (see Attribute).
  public IReadOnlyList<AttributeNode> Attributes { get; init; } = [];

  // `pub fn`: other files that use the module can call it.
  public bool IsPublic { get; init; }
}

public sealed record NativeFunctionDeclaration(
  string Name,
  IReadOnlyList<TypeParameter> TypeParameters,
  IReadOnlyList<ParameterDeclaration> Parameters,
  TypeNode? ReturnType,
  Span Span)
{
  // `@Range(min: 13)` written before it: struct values for code to read
  // while compiling (see Attribute).
  public IReadOnlyList<AttributeNode> Attributes { get; init; } = [];
}

public sealed record UseName(string Text, Span Span);

public sealed record UseItem(UseName Name, UseName? Alias, Span Span);

public sealed record UseDeclaration(
  IReadOnlyList<UseName> Path,
  UseName? Alias,
  IReadOnlyList<UseItem>? Items,
  Span Span)
{
  // `pub use common.report`: the names it brings in are also the module's
  // own, for the files that use it.
  public bool IsPublic { get; init; }

  // `pub use client` of a whole module of the program's own: the module is
  // passed on as a submodule (`use http.client`, `http.client.get`), which
  // the loader sees to; set by it.
  public bool PassesOnModule { get; init; }

  // The names a `pub use` passes on: each member's module, its name there
  // and the name it is given here (its rename, or itself). A whole module
  // (`pub use common`) gives none: one of the program's own is passed on
  // by the loader, anything else is reported.
  public IEnumerable<(string Module, UseName Member, string Name)> Members()
  {
    if (PassesOnModule)
    {
      yield break;
    }

    var path = string.Join('.', Path.Select(p => p.Text));
    if (Items is not null)
    {
      foreach (var item in Items.Where(i => i.Name.Text != ""))
      {
        yield return (path, item.Name, (item.Alias ?? item.Name).Text);
      }
    }
    else if (Path.Count > 1 && Path[^1].Text != "")
    {
      yield return (path[..path.LastIndexOf('.')], Path[^1], (Alias ?? Path[^1]).Text);
    }
  }
}

public sealed record ProgramNode(
  IReadOnlyList<UseDeclaration> Uses,
  IReadOnlyList<FunctionDeclaration> Functions,
  IReadOnlyList<NativeFunctionDeclaration> NativeFunctions,
  IReadOnlyList<Statement> Statements)
{
  public IReadOnlyList<StructDeclaration> Structs { get; init; } = [];

  public IReadOnlyList<EnumDeclaration> Enums { get; init; } = [];

  public IReadOnlyList<TraitDeclaration> Traits { get; init; } = [];

  public IReadOnlyList<TypeAliasDeclaration> TypeAliases { get; init; } = [];

  public IReadOnlyList<ImplDeclaration> Impls { get; init; } = [];

  public IReadOnlyList<TestDeclaration> Tests { get; init; } = [];
}

// `test "part 1 on the sample" { … }`: code `fors test` runs, without the
// file's top-level code, and `fors run` leaves out. `test` is a keyword only
// here, at the start of a top-level line before a text, so it stays a name
// everywhere else.
public sealed record TestDeclaration(string Name, Span NameSpan, BlockExpression Body, Span Span)
{
  // `@Range(min: 13)` written before it: struct values for code to read
  // while compiling (see Attribute).
  public IReadOnlyList<AttributeNode> Attributes { get; init; } = [];
}

// `type Grid = [(int, int): string]`: another name for a type, which is the
// same type wherever either is written; `type Pair[T] = (T, T)` takes type
// arguments, `Pair[int]`.
public sealed record TypeAliasDeclaration(string Name, Span NameSpan, TypeNode Type, Span Span)
{
  // `@Range(min: 13)` written before it: struct values for code to read
  // while compiling (see Attribute).
  public IReadOnlyList<AttributeNode> Attributes { get; init; } = [];

  public IReadOnlyList<TypeParameter> TypeParameters { get; init; } = [];

  // `pub type`: other files that use the module can use it.
  public bool IsPublic { get; init; }
}

// `trait Show { fn show(value: Self): string }`: functions a type can
// have, written for the type as Self; an impl gives their bodies.
public sealed record TraitDeclaration(
  string Name,
  Span NameSpan,
  IReadOnlyList<TraitFunction> Functions,
  Span Span)
{
  // `@Range(min: 13)` written before it: struct values for code to read
  // while compiling (see Attribute).
  public IReadOnlyList<AttributeNode> Attributes { get; init; } = [];

  // `pub trait`: other files that use the module can use it.
  public bool IsPublic { get; init; }
}

// A function a trait asks for: a signature without a body.
public sealed record TraitFunction(
  string Name,
  Span NameSpan,
  IReadOnlyList<ParameterDeclaration> Parameters,
  TypeNode? ReturnType,
  Span Span)
{
  // `@Range(min: 13)` written before it: struct values for code to read
  // while compiling (see Attribute).
  public IReadOnlyList<AttributeNode> Attributes { get; init; } = [];

  // A body written in the trait, which an impl leaving the function out
  // gets: the function as a generic one, `fn name[Self: Trait](…)`, so its
  // calls to the trait's functions go to the impl's.
  public FunctionDeclaration? Default { get; init; }
}

// `impl Show for Point { fn show(p: Point): string { … } }`: the bodies of
// a trait's functions for one type.
public sealed record ImplDeclaration(
  NamedType Trait,
  TypeNode Type,
  IReadOnlyList<FunctionDeclaration> Functions,
  Span Span)
{
  // `@Range(min: 13)` written before it: struct values for code to read
  // while compiling (see Attribute).
  public IReadOnlyList<AttributeNode> Attributes { get; init; } = [];

  // Written by the compiler for a derive (`struct User: json.Jsonable`),
  // not by hand, so the outline leaves it out.
  public bool IsDerived { get; init; }

  // A conditional impl's type parameters, `impl[T: Jsonable] Jsonable for
  // [T]`: the impl is for every type of that shape whose T has the traits.
  public IReadOnlyList<TypeParameter> TypeParameters { get; init; } = [];
}

// `enum Shape { Circle(int), Rect(int, int) }`: a value that is one of its
// cases, each holding values of its own types (or none: `Red`). Cases are
// separated by commas or line breaks, and used by their bare names.
public sealed record EnumDeclaration(
  string Name,
  Span NameSpan,
  IReadOnlyList<EnumCase> Cases,
  Span Span)
{
  // `@Range(min: 13)` written before it: struct values for code to read
  // while compiling (see Attribute).
  public IReadOnlyList<AttributeNode> Attributes { get; init; } = [];

  // `enum Result[T, E] { … }`: the names its cases' types may use.
  public IReadOnlyList<TypeParameter> TypeParameters { get; init; } = [];

  // `enum Direction: Ordered { … }`: traits it gets from its cases.
  public IReadOnlyList<NamedType> Derives { get; init; } = [];

  // `pub enum`: other files that use the module can use it and its cases.
  public bool IsPublic { get; init; }
}

public sealed record EnumCase(string Name, Span NameSpan, IReadOnlyList<TypeNode> Types, Span Span)
{
  // `@Range(min: 13)` written before it: struct values for code to read
  // while compiling (see Attribute).
  public IReadOnlyList<AttributeNode> Attributes { get; init; } = [];

  // `Rect(width: int, height: int)`: the values' names, one per type, or
  // null for a case whose values are by position.
  public IReadOnlyList<ValueName>? ValueNames { get; init; }
}

// A named value of a case, `width` in `Rect(width: int)`.
public sealed record ValueName(string Text, Span Span);

// `struct Point { x: int, y: int = 0 }`: a record of named fields, each
// with a type and maybe a default (a literal, or a list or map of them).
public sealed record StructDeclaration(
  string Name,
  Span NameSpan,
  IReadOnlyList<FieldDeclaration> Fields,
  Span Span)
{
  // `@Range(min: 13)` written before it: struct values for code to read
  // while compiling (see Attribute).
  public IReadOnlyList<AttributeNode> Attributes { get; init; } = [];

  // `struct LogLine[T] { … }`: the names its fields' types may use.
  public IReadOnlyList<TypeParameter> TypeParameters { get; init; } = [];

  // `struct Pos: Ordered { … }`: traits it gets from its fields.
  public IReadOnlyList<NamedType> Derives { get; init; } = [];

  // `pub struct`: other files that use the module can use it.
  public bool IsPublic { get; init; }

  // `..Article without(md_content)`: another struct's fields, copied in where
  // it stands. Pipeline.ExpandEmbeds turns them into fields before the
  // program is checked, so later stages never see one.
  public IReadOnlyList<EmbedDeclaration> Embeds { get; init; } = [];

  // The embeds once their fields are in: kept so the struct each names is
  // seen as used there (its `use`, hover, go-to-definition).
  public IReadOnlyList<EmbedDeclaration> Copied { get; init; } = [];
}

// `..Article without(md_content)` in a struct: Article's fields but those
// left out, coming after the first `Index` fields written.
public sealed record EmbedDeclaration(NamedType Type, IReadOnlyList<UseName> Without, int Index, Span Span);

public sealed record FieldDeclaration(string Name, Span NameSpan, TypeNode Type, Expression? Default, Span Span)
{
  // `@Range(min: 13)` written before it: struct values for code to read
  // while compiling (see Attribute).
  public IReadOnlyList<AttributeNode> Attributes { get; init; } = [];
}
