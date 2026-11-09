using Fors.Checking;
using Fors.Syntax;

namespace Fors.Tests;

// The type checker's types: equality, printing, which types fit where, and
// turning written types into them. Types are written as Fors source and
// converted, so the tests read like the language.
public class TypeSymbolTests
{
  private const string Prefix = "fn f(x: ";

  private static (TypeSymbol Type, List<Diagnostic> Diagnostics, string Source) ConvertWithDiagnostics(
    string type,
    params string[] typeParameters)
  {
    var source = Prefix + type + ") {}";
    var parameter = Assert.Single(Assert.Single(Pipeline.Parse(source).Program.Functions).Parameters);
    var diagnostics = new DiagnosticBag();
    var symbol = TypeSymbol.FromNode(parameter.Type, typeParameters.ToHashSet(), diagnostics);
    return (symbol, diagnostics.ToList(), source);
  }

  private static TypeSymbol Convert(string type, params string[] typeParameters)
  {
    var (symbol, diagnostics, _) = ConvertWithDiagnostics(type, typeParameters);
    Assert.Empty(diagnostics);
    return symbol;
  }

  private static string Covered(string source, Span span) => source[span.Start.Index..span.End.Index];

  private static FunctionTypeSymbol Function(TypeSymbol returnType, params TypeSymbol[] parameters) =>
    new([.. parameters], returnType);

  // Equality

  [Fact]
  public void Primitives_AreEqualByName()
  {
    Assert.Equal(TypeSymbol.Int, new PrimitiveTypeSymbol("int"));
    Assert.NotEqual(TypeSymbol.Int, TypeSymbol.String);
    Assert.NotEqual(TypeSymbol.Unknown, TypeSymbol.Never);
  }

  [Fact]
  public void Lists_AreEqualByElement()
  {
    Assert.Equal(new ListTypeSymbol(TypeSymbol.Int), new ListTypeSymbol(TypeSymbol.Int));
    Assert.NotEqual(new ListTypeSymbol(TypeSymbol.Int), new ListTypeSymbol(TypeSymbol.String));
    Assert.NotEqual<TypeSymbol>(new ListTypeSymbol(TypeSymbol.Int), TypeSymbol.Int);
  }

  [Fact]
  public void Maps_AreEqualByKeyAndValue()
  {
    var map = new MapTypeSymbol(TypeSymbol.String, TypeSymbol.Int);

    Assert.Equal(map, new MapTypeSymbol(TypeSymbol.String, TypeSymbol.Int));
    Assert.NotEqual(map, new MapTypeSymbol(TypeSymbol.Int, TypeSymbol.Int));
    Assert.NotEqual(map, new MapTypeSymbol(TypeSymbol.String, TypeSymbol.String));
  }

  // The parameters are two separate lists, which the generated record
  // equality would compare by reference.
  [Fact]
  public void FunctionTypes_AreEqualByTheirParameterLists()
  {
    var first = Function(TypeSymbol.Bool, TypeSymbol.Int, TypeSymbol.String);
    var second = Function(TypeSymbol.Bool, TypeSymbol.Int, TypeSymbol.String);

    Assert.NotSame(first.Parameters, second.Parameters);
    Assert.Equal(first, second);
    Assert.True(first == second);
    Assert.Equal(first.GetHashCode(), second.GetHashCode());
  }

  [Fact]
  public void FunctionTypes_DifferInParametersOrReturnType()
  {
    var function = Function(TypeSymbol.Bool, TypeSymbol.Int);

    Assert.NotEqual(function, Function(TypeSymbol.Bool, TypeSymbol.String));
    Assert.NotEqual(function, Function(TypeSymbol.Bool, TypeSymbol.Int, TypeSymbol.Int));
    Assert.NotEqual(function, Function(TypeSymbol.Bool));
    Assert.NotEqual(function, Function(TypeSymbol.Int, TypeSymbol.Int));
  }

  [Fact]
  public void NestedTypes_AreEqualAllTheWayDown()
  {
    Assert.Equal(Convert("[string: [fn(int): [bool]]]"), Convert("[string: [fn(int): [bool]]]"));
    Assert.NotEqual(Convert("[string: [fn(int): [bool]]]"), Convert("[string: [fn(int): [int]]]"));
  }

  [Fact]
  public void EqualTypes_WorkAsDictionaryKeys()
  {
    var seen = new HashSet<TypeSymbol> { Convert("fn([int]): [string: bool]") };

    Assert.Contains(Convert("fn([int]): [string: bool]"), seen);
    Assert.DoesNotContain(Convert("fn([int]): [string: int]"), seen);
  }

  // Printing

  [Fact]
  public void Primitives_PrintTheirNames()
  {
    Assert.Equal("int", TypeSymbol.Int.ToString());
    Assert.Equal("string", TypeSymbol.String.ToString());
    Assert.Equal("bool", TypeSymbol.Bool.ToString());
    Assert.Equal("none", TypeSymbol.None.ToString());
    Assert.Equal("range", TypeSymbol.Range.ToString());
    Assert.Equal("unknown", TypeSymbol.Unknown.ToString());
    Assert.Equal("never", TypeSymbol.Never.ToString());
  }

  // Written types print back exactly as written.
  [Theory]
  [InlineData("int")]
  [InlineData("[int]")]
  [InlineData("[[string]]")]
  [InlineData("[string: int]")]
  [InlineData("[string: [int]]")]
  [InlineData("[[int]: bool]")]
  [InlineData("fn(): none")]
  [InlineData("fn(int): int")]
  [InlineData("fn(int, string): bool")]
  [InlineData("fn(fn(int): int): [string]")]
  [InlineData("[fn(int): int]")]
  [InlineData("[fn(int): none: int]")]
  public void Types_PrintAsWritten(string type)
  {
    Assert.Equal(type, Convert(type).ToString());
  }

  // The return type is always printed, so a function type inside a map
  // can't be read as a map key's type.
  [Theory]
  [InlineData("fn()", "fn(): none")]
  [InlineData("fn(int)", "fn(int): none")]
  [InlineData("[fn(int)]", "[fn(int): none]")]
  public void FunctionTypes_AlwaysPrintTheirReturnType(string type, string expected)
  {
    Assert.Equal(expected, Convert(type).ToString());
  }

  // Which types fit where

  [Theory]
  [InlineData("int", "int", true)]
  [InlineData("string", "string", true)]
  [InlineData("bool", "bool", true)]
  [InlineData("none", "none", true)]
  [InlineData("range", "range", true)]
  [InlineData("int", "string", false)]
  [InlineData("string", "int", false)]
  [InlineData("bool", "int", false)]
  [InlineData("int", "none", false)]
  [InlineData("none", "int", false)]
  [InlineData("range", "[int]", false)]
  [InlineData("[int]", "range", false)]
  public void Primitives_FitOnlyThemselves(string expected, string actual, bool fits)
  {
    Assert.Equal(fits, TypeSymbol.IsAssignable(Convert(expected), Convert(actual)));
  }

  [Theory]
  [InlineData("unknown", "int")]
  [InlineData("int", "unknown")]
  [InlineData("unknown", "[string: int]")]
  [InlineData("fn(int): int", "unknown")]
  [InlineData("[int]", "[unknown]")]
  [InlineData("[unknown]", "[int]")]
  [InlineData("[string: unknown]", "[string: int]")]
  [InlineData("[unknown: int]", "[string: int]")]
  [InlineData("[[int]]", "[[unknown]]")]
  [InlineData("fn(unknown): int", "fn(string): int")]
  [InlineData("fn(int): unknown", "fn(int): string")]
  public void Unknown_FitsEverywhereAndAcceptsEverything(string expected, string actual)
  {
    Assert.True(TypeSymbol.IsAssignable(Convert(expected), Convert(actual)));
  }

  [Theory]
  [InlineData("[int]", "[int]", true)]
  [InlineData("[[string]]", "[[string]]", true)]
  [InlineData("[int]", "[string]", false)]
  [InlineData("[[int]]", "[[string]]", false)]
  [InlineData("[int]", "int", false)]
  [InlineData("int", "[int]", false)]
  [InlineData("[int]", "[[int]]", false)]
  public void Lists_FitWhenTheirItemsFit(string expected, string actual, bool fits)
  {
    Assert.Equal(fits, TypeSymbol.IsAssignable(Convert(expected), Convert(actual)));
  }

  [Theory]
  [InlineData("[string: int]", "[string: int]", true)]
  [InlineData("[string: int]", "[int: int]", false)]
  [InlineData("[string: int]", "[string: string]", false)]
  [InlineData("[string: [int]]", "[string: [bool]]", false)]
  [InlineData("[string: int]", "[string]", false)]
  [InlineData("[string]", "[string: string]", false)]
  public void Maps_FitWhenKeysAndValuesFit(string expected, string actual, bool fits)
  {
    Assert.Equal(fits, TypeSymbol.IsAssignable(Convert(expected), Convert(actual)));
  }

  [Theory]
  [InlineData("fn(): int", "fn(): int", true)]
  [InlineData("fn(): none", "fn(): none", true)]
  [InlineData("fn(int, string): bool", "fn(int, string): bool", true)]
  [InlineData("fn(int)", "fn(int): none", true)]
  [InlineData("fn(): int", "fn(): string", false)]
  [InlineData("fn(int): int", "fn(int, int): int", false)]
  [InlineData("fn(int, int): int", "fn(int): int", false)]
  [InlineData("fn(): int", "fn(int): int", false)]
  [InlineData("fn(int, string): int", "fn(bool, string): int", false)]
  [InlineData("fn(int, string): int", "fn(int, bool): int", false)]
  [InlineData("fn(int, string, bool): int", "fn(int, string, int): int", false)]
  [InlineData("fn([int]): none", "fn([string]): none", false)]
  [InlineData("fn(fn(int): int): none", "fn(fn(int): string): none", false)]
  [InlineData("fn(int): int", "int", false)]
  [InlineData("int", "fn(): int", false)]
  public void FunctionTypes_FitWhenParametersAndReturnTypeFit(string expected, string actual, bool fits)
  {
    Assert.Equal(fits, TypeSymbol.IsAssignable(Convert(expected), Convert(actual)));
  }

  // Code that never finishes, such as a break, fits wherever a value is
  // expected, but nothing ordinary fits where never is expected.
  [Fact]
  public void Never_FitsEverywhereButAcceptsNothingElse()
  {
    var never = TypeSymbol.Never;

    Assert.True(TypeSymbol.IsAssignable(TypeSymbol.Int, never));
    Assert.True(TypeSymbol.IsAssignable(Convert("[string: int]"), never));
    Assert.True(TypeSymbol.IsAssignable(Convert("fn(int): int"), never));
    Assert.True(TypeSymbol.IsAssignable(never, never));
    Assert.True(TypeSymbol.IsAssignable(TypeSymbol.Unknown, never));
    Assert.True(TypeSymbol.IsAssignable(never, TypeSymbol.Unknown));

    Assert.False(TypeSymbol.IsAssignable(never, TypeSymbol.Int));
    Assert.False(TypeSymbol.IsAssignable(never, TypeSymbol.None));
    Assert.False(TypeSymbol.IsAssignable(never, Convert("[int]")));
  }

  [Fact]
  public void Never_FitsInsideOtherTypes()
  {
    var listOfNever = new ListTypeSymbol(TypeSymbol.Never);

    Assert.True(TypeSymbol.IsAssignable(Convert("[int]"), listOfNever));
    Assert.False(TypeSymbol.IsAssignable(listOfNever, Convert("[int]")));
    Assert.True(TypeSymbol.IsAssignable(Convert("fn(): int"), Function(TypeSymbol.Never)));
  }

  // Parameters are checked with the sides swapped: the stored function is
  // called with what the expected type's parameters say, so it has to
  // accept those. A function that only takes never can't be given an int.
  [Fact]
  public void FunctionParameters_AreCheckedWithTheSidesSwapped()
  {
    var takesInt = Function(TypeSymbol.None, TypeSymbol.Int);
    var takesNever = Function(TypeSymbol.None, TypeSymbol.Never);

    Assert.False(TypeSymbol.IsAssignable(takesInt, takesNever));
    Assert.True(TypeSymbol.IsAssignable(takesNever, takesInt));
  }

  [Fact]
  public void ReturnTypes_AreCheckedTheNormalWayRound()
  {
    var returnsInt = Function(TypeSymbol.Int);
    var returnsNever = Function(TypeSymbol.Never);

    Assert.True(TypeSymbol.IsAssignable(returnsInt, returnsNever));
    Assert.False(TypeSymbol.IsAssignable(returnsNever, returnsInt));
  }

  // Converting written types

  [Theory]
  [InlineData("int")]
  [InlineData("string")]
  [InlineData("bool")]
  [InlineData("none")]
  [InlineData("range")]
  [InlineData("unknown")]
  public void BuiltinNames_ConvertToTheirSymbols(string name)
  {
    var expected = name switch
    {
      "int" => TypeSymbol.Int,
      "string" => TypeSymbol.String,
      "bool" => TypeSymbol.Bool,
      "none" => TypeSymbol.None,
      "range" => TypeSymbol.Range,
      _ => TypeSymbol.Unknown,
    };

    Assert.Same(expected, Convert(name));
  }

  [Fact]
  public void CompoundTypes_ConvertTheirParts()
  {
    Assert.Equal(new ListTypeSymbol(TypeSymbol.Int), Convert("[int]"));
    Assert.Equal(new MapTypeSymbol(TypeSymbol.String, TypeSymbol.Bool), Convert("[string: bool]"));
    Assert.Equal(
      Function(new ListTypeSymbol(TypeSymbol.String), TypeSymbol.Int, TypeSymbol.Bool),
      Convert("fn(int, bool): [string]"));
  }

  [Fact]
  public void MapTypes_KeepKeyAndValueApart()
  {
    var map = Assert.IsType<MapTypeSymbol>(Convert("[string: int]"));

    Assert.Equal(TypeSymbol.String, map.Key);
    Assert.Equal(TypeSymbol.Int, map.Value);
  }

  [Fact]
  public void FunctionTypes_WithoutAReturnType_ReturnNone()
  {
    Assert.Equal(Function(TypeSymbol.None, TypeSymbol.Int), Convert("fn(int)"));
    Assert.Equal(Function(TypeSymbol.None), Convert("fn()"));
  }

  [Fact]
  public void AnUnknownName_IsReportedAtTheNameAndBecomesUnknown()
  {
    var (symbol, diagnostics, source) = ConvertWithDiagnostics("strng");

    Assert.Same(TypeSymbol.Unknown, symbol);
    var diagnostic = Assert.Single(diagnostics);
    Assert.Equal("unknown type 'strng'", diagnostic.Message);
    Assert.Equal("strng", Covered(source, diagnostic.Span));
    Assert.Equal(Prefix.Length + 1, diagnostic.Span.Start.Column);
  }

  [Fact]
  public void AnUnknownNameDeepInside_IsReportedOnceAtItself()
  {
    var (symbol, diagnostics, source) = ConvertWithDiagnostics("[string: [fn(int): strng]]");

    Assert.Equal("[string: [fn(int): unknown]]", symbol.ToString());
    var diagnostic = Assert.Single(diagnostics);
    Assert.Equal("unknown type 'strng'", diagnostic.Message);
    Assert.Equal("strng", Covered(source, diagnostic.Span));
  }

  [Fact]
  public void SeveralUnknownNames_AreEachReportedInOrder()
  {
    var (symbol, diagnostics, source) = ConvertWithDiagnostics("fn(foo, int): [bar: baz]");

    Assert.Equal("fn(unknown, int): [unknown: unknown]", symbol.ToString());
    Assert.Equal(
      ["unknown type 'foo'", "unknown type 'bar'", "unknown type 'baz'"],
      diagnostics.Select(d => d.Message));
    Assert.Equal(["foo", "bar", "baz"], diagnostics.Select(d => Covered(source, d.Span)));
  }

  // never is written for a function that never finishes, such as todo.
  [Fact]
  public void Never_IsATypeName()
  {
    var (symbol, diagnostics, _) = ConvertWithDiagnostics("never");

    Assert.Same(TypeSymbol.Never, symbol);
    Assert.Empty(diagnostics);
  }

  [Theory]
  [InlineData("Int")]
  [InlineData("list")]
  [InlineData("function")]
  public void NamesThatArentTypes_AreReported(string name)
  {
    var (symbol, diagnostics, _) = ConvertWithDiagnostics(name);

    Assert.Same(TypeSymbol.Unknown, symbol);
    Assert.Equal($"unknown type '{name}'", Assert.Single(diagnostics).Message);
  }

  // A type parameter becomes a type of its own, without an error, so a call
  // can work out what it stands for; Substitute erases it where it can't.
  [Fact]
  public void ATypeParameter_BecomesATypeParameterSymbol()
  {
    Assert.Equal(new TypeParameterSymbol("T"), Convert("T", "T"));
    Assert.Equal("[K: [V]]", Convert("[K: [V]]", "K", "V").ToString());
    Assert.Equal("fn(T): U", Convert("fn(T): U", "T", "U").ToString());
  }

  [Fact]
  public void ATypeParameterDeepInside_SitsNextToATypo()
  {
    var (symbol, diagnostics, source) = ConvertWithDiagnostics("[fn(T): strng]", "T");

    Assert.Equal("[fn(T): unknown]", symbol.ToString());
    var diagnostic = Assert.Single(diagnostics);
    Assert.Equal("strng", Covered(source, diagnostic.Span));
  }

  // Substitute replaces each type parameter by what it is bound to, at any
  // depth, and one that isn't bound by unknown.
  [Theory]
  [InlineData("T", "int")]
  [InlineData("[T]", "[int]")]
  [InlineData("[K: [V]]", "[string: [unknown]]")]
  [InlineData("fn(T, U): [T]", "fn(int, unknown): [int]")]
  [InlineData("[fn(K): T]", "[fn(string): int]")]
  [InlineData("int", "int")]
  [InlineData("[[unknown]]", "[[unknown]]")]
  [InlineData("V", "unknown")]
  public void Substitute_ReplacesTypeParameters(string type, string expected)
  {
    var bindings = new Dictionary<string, TypeSymbol> { ["T"] = TypeSymbol.Int, ["K"] = TypeSymbol.String };

    var substituted = TypeSymbol.Substitute(Convert(type, "T", "U", "K", "V"), bindings);

    Assert.Equal(expected, substituted.ToString());
  }

  [Fact]
  public void Substitute_WithNoBindings_ErasesEveryTypeParameter()
  {
    var erased = TypeSymbol.Substitute(Convert("fn([T], [K: V]): T", "T", "K", "V"), new Dictionary<string, TypeSymbol>());

    Assert.Equal(Convert("fn([unknown], [unknown: unknown]): unknown"), erased);
  }

  [Theory]
  [InlineData("U")]
  [InlineData("t")]
  [InlineData("Ts")]
  public void ANameNotInTheTypeParameters_IsReported(string name)
  {
    var (symbol, diagnostics, _) = ConvertWithDiagnostics(name, "T");

    Assert.Same(TypeSymbol.Unknown, symbol);
    Assert.Equal($"unknown type '{name}'", Assert.Single(diagnostics).Message);
  }

  [Fact]
  public void ATypeParameterNamedLikeABuiltin_StaysTheBuiltin()
  {
    Assert.Same(TypeSymbol.Int, Convert("int", "int"));
  }

  // The parser has already reported a missing type, so converting it adds
  // no second error.
  [Fact]
  public void AMissingType_BecomesUnknownWithoutASecondError()
  {
    var source = "fn f(x: ) {}";
    var parse = Pipeline.Parse(source);
    var parameter = Assert.Single(Assert.Single(parse.Program.Functions).Parameters);
    var diagnostics = new DiagnosticBag();

    Assert.NotEmpty(parse.Diagnostics);
    Assert.IsType<ErrorType>(parameter.Type);
    Assert.Same(TypeSymbol.Unknown, TypeSymbol.FromNode(parameter.Type, new HashSet<string>(), diagnostics));
    Assert.Empty(diagnostics);
  }

  [Fact]
  public void AMissingTypeInside_LeavesTheRestConverted()
  {
    var source = "fn f(x: [string: ]) {}";
    var parameter = Assert.Single(Assert.Single(Pipeline.Parse(source).Program.Functions).Parameters);
    var diagnostics = new DiagnosticBag();

    var symbol = TypeSymbol.FromNode(parameter.Type, new HashSet<string>(), diagnostics);

    Assert.Equal("[string: unknown]", symbol.ToString());
    Assert.Empty(diagnostics);
  }
}
