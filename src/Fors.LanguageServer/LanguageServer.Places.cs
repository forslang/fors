using Fors.LanguageServer.Lsp;
using Fors.Lexing;
using Fors.Syntax;

namespace Fors.LanguageServer;

// What kind of name belongs where the cursor is, read from the tokens
// before it, so completion offers types after `-> x: `, `fn f(a: `, `): `
// and `impl Show for `, and traits after `[T: `, `struct Pos: `, `impl `
// and a `+` in those lists; anything else is a value.
internal partial class LanguageServer
{
  private enum Place
  {
    Value,
    Type,
    Trait,
  }

  // tokens are those before the word being typed.
  private static Place PlaceAfter(IReadOnlyList<Token> tokens)
  {
    var i = tokens.Count - 1;
    if (i < 0)
    {
      return Place.Value;
    }

    switch (tokens[i].Kind)
    {
      case TokenKind.Impl:
        return Place.Trait;
      case TokenKind.For when IsImplHead(tokens, i):
        return Place.Type;
      case TokenKind.Colon:
        return PlaceAfterColon(tokens, i);
      case TokenKind.Plus:
      {
        // `T: Show + `, `struct Pos: Ordered + `
        var j = i - 1;
        while (j >= 0 && tokens[j].Kind is TokenKind.Identifier or TokenKind.Dot or TokenKind.Plus)
        {
          j--;
        }

        return j >= 0 && tokens[j].Kind == TokenKind.Colon && PlaceAfterColon(tokens, j) == Place.Trait
          ? Place.Trait
          : Place.Value;
      }
      case TokenKind.LeftBracket or TokenKind.LeftParen or TokenKind.Comma:
        return InsideType(tokens, i) ? Place.Type : Place.Value;
      default:
        return Place.Value;
    }
  }

  // `impl Show for `: a `for` on the line of an `impl`.
  private static bool IsImplHead(IReadOnlyList<Token> tokens, int i)
  {
    for (var j = i - 1; j >= 0 && tokens[j].Kind is not (TokenKind.Terminator or TokenKind.LeftBrace); j--)
    {
      if (tokens[j].Kind == TokenKind.Impl)
      {
        return true;
      }
    }

    return false;
  }

  private static Place PlaceAfterColon(IReadOnlyList<Token> tokens, int colon)
  {
    var p = colon - 1;
    if (p < 0)
    {
      return Place.Value;
    }

    // `fn f(): `, `fn(x: int): `, `fn(int): `: a return type.
    if (tokens[p].Kind == TokenKind.RightParen)
    {
      return Place.Type;
    }

    if (tokens[p].Kind == TokenKind.RightBracket)
    {
      // `struct Box[T]: Ordered`
      var open = Opener(tokens, p);
      return open > 1 && tokens[open - 1].Kind == TokenKind.Identifier
                      && tokens[open - 2].Kind is TokenKind.Struct or TokenKind.Enum
        ? Place.Trait
        : Place.Value;
    }

    if (tokens[p].Kind != TokenKind.Identifier)
    {
      return Place.Value;
    }

    var before = p - 1 >= 0 ? tokens[p - 1].Kind : TokenKind.EOF;
    if (before is TokenKind.Arrow || (before is TokenKind.Mut && p - 2 >= 0 && tokens[p - 2].Kind == TokenKind.Arrow))
    {
      return Place.Type;
    }

    if (before is TokenKind.Struct or TokenKind.Enum)
    {
      return Place.Trait;
    }

    var opener = Enclosing(tokens, p);
    if (opener < 0)
    {
      return Place.Value;
    }

    switch (tokens[opener].Kind)
    {
      // a function's or lambda's parameters; a call's named arguments are values
      case TokenKind.LeftParen:
        return IsFunctionHead(tokens, opener) ? Place.Type : Place.Value;
      // `fn f[T: `, `struct Box[T: `: a type parameter's traits; `[K: ` in a
      // type is a map type's value; in an expression, a map's value
      case TokenKind.LeftBracket:
        if (opener > 1 && tokens[opener - 1].Kind == TokenKind.Identifier
                       && tokens[opener - 2].Kind is TokenKind.Fn or TokenKind.Struct or TokenKind.Enum)
        {
          return Place.Trait;
        }

        return InsideType(tokens, opener) ? Place.Type : Place.Value;
      // a struct's field
      case TokenKind.LeftBrace:
        for (var j = opener - 1; j >= 0 && tokens[j].Kind != TokenKind.Terminator; j--)
        {
          if (tokens[j].Kind == TokenKind.Struct)
          {
            return Place.Type;
          }
        }

        return Place.Value;
      default:
        return Place.Value;
    }
  }

  // `fn name(` or a lambda's `fn(`.
  private static bool IsFunctionHead(IReadOnlyList<Token> tokens, int paren) =>
    (paren > 0 && tokens[paren - 1].Kind == TokenKind.Fn)
    || (paren > 1 && tokens[paren - 1].Kind == TokenKind.Identifier && tokens[paren - 2].Kind == TokenKind.Fn)
    || (paren > 0 && tokens[paren - 1].Kind == TokenKind.RightBracket && Opener(tokens, paren - 1) is var open
        && open > 1 && tokens[open - 1].Kind == TokenKind.Identifier && tokens[open - 2].Kind == TokenKind.Fn);

  // Whether the bracket or comma at i is part of a type: `x: [`, `x: [int, `,
  // `x: fn(`, `x: (int, `.
  private static bool InsideType(IReadOnlyList<Token> tokens, int i)
  {
    var opener = tokens[i].Kind is TokenKind.LeftBracket or TokenKind.LeftParen ? i : Enclosing(tokens, i);
    if (opener < 0)
    {
      return false;
    }

    // `fn(` in a type, or a lambda's or declaration's parameters (whose
    // names come first, so a comma there starts a name, not a type)
    if (tokens[opener].Kind == TokenKind.LeftParen && opener > 0 && tokens[opener - 1].Kind == TokenKind.Fn)
    {
      return opener > 1 && IsTypeStart(tokens, opener - 2);
    }

    return opener > 0 && IsTypeStart(tokens, opener - 1);
  }

  // Whether what follows the token at i is a type.
  private static bool IsTypeStart(IReadOnlyList<Token> tokens, int i) =>
    i >= 0 && tokens[i].Kind switch
    {
      TokenKind.Colon => PlaceAfterColon(tokens, i) == Place.Type,
      TokenKind.LeftBracket or TokenKind.LeftParen or TokenKind.Comma => InsideType(tokens, i),
      TokenKind.For => IsImplHead(tokens, i),
      _ => false,
    };

  // The unclosed bracket around the token at i, or -1.
  private static int Enclosing(IReadOnlyList<Token> tokens, int i)
  {
    var depth = 0;
    for (var j = i - 1; j >= 0; j--)
    {
      switch (tokens[j].Kind)
      {
        case TokenKind.RightParen or TokenKind.RightBracket or TokenKind.RightBrace:
          depth++;
          break;
        case TokenKind.LeftParen or TokenKind.LeftBracket or TokenKind.LeftBrace:
          if (depth == 0)
          {
            return j;
          }

          depth--;
          break;
      }
    }

    return -1;
  }

  // The bracket that the closing one at i closes.
  private static int Opener(IReadOnlyList<Token> tokens, int i)
  {
    var depth = 0;
    for (var j = i; j >= 0; j--)
    {
      if (tokens[j].Kind is TokenKind.RightParen or TokenKind.RightBracket or TokenKind.RightBrace)
      {
        depth++;
      }
      else if (tokens[j].Kind is TokenKind.LeftParen or TokenKind.LeftBracket or TokenKind.LeftBrace && --depth == 0)
      {
        return j;
      }
    }

    return -1;
  }

  private static readonly string[] BuiltinTypes = ["int", "float", "string", "bool", "none", "range"];

  // The types a type can name here: the built-in ones, the file's structs
  // and enums, the type parameters of the function around the cursor, Self
  // in a trait or impl, and the modules a type can come from.
  private static IEnumerable<CompletionItem> TypeItems(ProgramNode program, AnalysisResult analysis, int offset) =>
  [
    .. program.Functions.Where(f => Inside(f.Span, offset)).SelectMany(f => f.TypeParameters)
      .Concat(program.Structs.Where(s => Inside(s.Span, offset)).SelectMany(s => s.TypeParameters))
      .Concat(program.Enums.Where(e => Inside(e.Span, offset)).SelectMany(e => e.TypeParameters))
      .Select(t => new CompletionItem(t.Name, CompletionItemKind.TypeParameter, "a type parameter")),
    .. program.Traits.Any(t => Inside(t.Span, offset)) || program.Impls.Any(i => Inside(i.Span, offset))
      ? [new CompletionItem("Self", CompletionItemKind.TypeParameter, "the type the trait is for")]
      : Array.Empty<CompletionItem>(),
    .. BuiltinTypes.Select(t => new CompletionItem(t, CompletionItemKind.Keyword)),
    new CompletionItem("Set", CompletionItemKind.Struct, "Set[T]: each value at most once"),
    .. analysis.Structs.Where(s => !s.Name.Contains('.'))
      .Select(s => new CompletionItem(s.Name, CompletionItemKind.Struct)),
    .. analysis.Enums.Select(e => new CompletionItem(e.Name, CompletionItemKind.Enum, e.Detail,
      e.Documentation == "" ? null : new MarkupContent(e.Documentation))),
    .. analysis.TypeAliases.Select(a => new CompletionItem(a.Name, CompletionItemKind.TypeParameter, a.Detail,
      a.Documentation == "" ? null : new MarkupContent(a.Documentation))),
    .. ModuleAliases(program),
  ];

  // Whether an item of this kind can stand where a type or a trait goes.
  private static bool Fits(Place place, CompletionItemKind kind) => place == Place.Trait
    ? kind == CompletionItemKind.Interface
    : kind is CompletionItemKind.Struct or CompletionItemKind.Enum or CompletionItemKind.TypeParameter;

  private static IEnumerable<CompletionItem> TraitItems(ProgramNode program, AnalysisResult analysis) =>
  [
    .. analysis.Traits.Select(t => new CompletionItem(t.Name, CompletionItemKind.Interface, t.Detail,
      t.Documentation == "" ? null : new MarkupContent(t.Documentation))),
    .. ModuleAliases(program),
  ];

  // The modules a file's `use`s name whole, so `common.Point` can follow.
  private static IEnumerable<CompletionItem> ModuleAliases(ProgramNode program) =>
    program.Uses.Where(u => u.Items is null && u.Path.Count > 0)
      .Select(u => (u.Alias ?? u.Path[^1]).Text)
      .Where(n => n != "" && char.IsAsciiLetterLower(n[0]))
      .Select(n => new CompletionItem(n, CompletionItemKind.Module));

  private static bool Inside(Span span, int offset) => span.Start.Index <= offset && offset <= span.End.Index;
}
