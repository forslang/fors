using Fors.Checking;
using Fors.Syntax;

namespace Fors.Tests;

// The type the checker finds for each expression, which the native backend
// compiles from, and the program it checked, which the backend gets.
public class ExpressionTypeTests
{
  private static (ProgramNode Program, IReadOnlyDictionary<Expression, TypeSymbol> Types) Check(string source)
  {
    var (program, types, _, diagnostics) = Pipeline.CheckProgram(source, null);
    Assert.Null(diagnostics);
    return (program!, types!);
  }

  private static T Find<T>(ProgramNode program, Func<T, bool>? where = null) where T : class =>
    AllNodes(program).OfType<T>().First(node => where?.Invoke(node) ?? true);

  private static IEnumerable<object> AllNodes(ProgramNode program) =>
    program.Statements.Cast<object>()
      .Concat(program.Functions.Select(f => f.Body))
      .SelectMany(TypeChecker.Descendants);

  private static string TypeOf(string source, Func<Expression, bool> where)
  {
    var (program, types) = Check(source);
    return types[Find(program, where)].ToString();
  }

  [Theory]
  [InlineData("1 + 2 >> print", "int")]
  [InlineData("\"a\" ++ \"b\" >> print", "string")]
  [InlineData("[1, 2] >> print", "[int]")]
  [InlineData("[\"a\": 1] >> print", "[string: int]")]
  [InlineData("(1, true) >> print", "(int, bool)")]
  public void ALiteralOrOperator_HasItsType(string source, string expected)
  {
    var (program, types) = Check(source);
    var printed = (CallExpression)((ExpressionStatement)program.Statements[0]).Expression;

    Assert.Equal(expected, types[printed.Arguments[0]].ToString());
  }

  [Fact]
  public void ALambda_HasTheTypeItWasInferredAs()
  {
    const string source = "[1, 2] >> std.lists.map(fn(x) { x * 2 }) -> doubled\ndoubled >> print";

    Assert.Equal("fn(int): int", TypeOf(source, e => e is LambdaExpression));
    Assert.Equal("[int]", TypeOf(source, e => e is CallExpression { IsPiped: true, Callee: FieldExpression }));
  }

  [Fact]
  public void ACallToAGenericFunction_HasItsTypesFilledIn()
  {
    const string source = """
      fn first[T](xs: [T]): T? { xs >> get(0) }
      ["a"] >> first >> print
      """;

    Assert.Equal("string?", TypeOf(source, e => e is CallExpression { Callee: NameExpression { Name: "first" } }));
  }

  [Fact]
  public void ANameInsideAFunction_HasItsVariablesType()
  {
    const string source = """
      fn twice(word: string): string { word ++ word }
      "a" >> twice >> print
      """;

    Assert.Equal("string", TypeOf(source, e => e is NameExpression { Name: "word" }));
  }

  // A program touching most kinds of expression: every value has a type.
  // Not values, so left out: a call's callee when it is a name or a path
  // (a struct or case being made, a module's function, which the backend
  // knows by what it refers to) and a named argument's `x:` wrapper (its
  // value has one).
  [Fact]
  public void EveryExpressionOfAProgram_HasAType()
  {
    const string source = """
      struct Point { x: int, y: int }
      enum Shape { Circle(int), Square(int) }
      fn area(s: Shape): int { s >> match { Circle(r) { 3 * r * r } Square(side) { side * side } } }
      fn halve(n: int): int? { if n % 2 == 0 { n / 2 } else { none } }
      Point(x: 1, y: 2) -> p
      p.x + p.y >> print
      [Circle(1), Square(2)] >> for s { s >> area } >> print
      (4 >> halve ?? 0) >> print
      (3 >> halve) ?>> string >> print
      0 -> mut total
      1..=3 >> for i { total + i => total }
      "total {total}" >> print
      (1, "a") -> (n, word)
      n >> then m { m * 10 } >> print
      word >> std.strings.upper >> print
      [1, 2] >> std.lists.map(fn(x) { x + 1 }) >> print
      """;
    var (program, types) = Check(source);

    var nodes = AllNodes(program).ToList();
    var notValues = nodes.OfType<CallExpression>()
      .Where(call => call.Callee is NameExpression or FieldExpression)
      .SelectMany(call => TypeChecker.Descendants(call.Callee))
      .Concat(nodes.OfType<NamedArgumentExpression>())
      .ToHashSet(ReferenceEqualityComparer.Instance);

    var untyped = nodes.OfType<Expression>().Where(e => !types.ContainsKey(e) && !notValues.Contains(e)).ToList();

    Assert.True(untyped.Count == 0,
      string.Join(", ", untyped.Select(e => $"{e.GetType().Name}@{e.Span.Start.Line}:{e.Span.Start.Column}")));
  }

  [Fact]
  public void AProgramWithErrors_GivesItsErrorsAndNoTypes()
  {
    var (program, types, _, diagnostics) = Pipeline.CheckProgram("1 + \"a\" >> print", null);

    Assert.Null(program);
    Assert.Null(types);
    Assert.NotEmpty(diagnostics!);
  }
}
