using Fors.Syntax;

namespace Fors.Tests;

public class PrinterTests
{
  // The printer ignores spans, so every node shares one dummy span.
  private static readonly Span P = new(new(0, 1, 1), new(0, 1, 1));

  private static NameExpression Name(string name) => new(name, P);

  private static IntLiteralExpression Int(int value) => new(value, P);

  private static StringLiteralExpression Str(string value) => new(value, P);

  private static ExpressionStatement Stmt(Expression expression) => new(expression, P);

  private static BlockExpression Block(params Statement[] statements) => new(statements, P);

  private static BlockExpression Block(Expression expression) => Block(Stmt(expression));

  private static CallExpression Call(string callee, params Expression[] arguments) => new(Name(callee), arguments, P);

  private static BinaryExpression Binary(BinaryOperator op, Expression left, Expression right) =>
    new(op, left, right, P);

  private static NamedType Type(string name) => new(name, P);

  [Fact]
  public void Literals_AndNames_PrintAsWrittenInSource()
  {
    Assert.Equal("9", Printer.Print(Int(9)));
    Assert.Equal("\"Fizz\"", Printer.Print(Str("Fizz")));
    Assert.Equal("\"\"", Printer.Print(Str("")));
    Assert.Equal("true", Printer.Print(new BoolLiteralExpression(true, P)));
    Assert.Equal("false", Printer.Print(new BoolLiteralExpression(false, P)));
    Assert.Equal("none", Printer.Print(new NoneLiteralExpression(P)));
    Assert.Equal("fizz_buzz", Printer.Print(Name("fizz_buzz")));
  }

  [Fact]
  public void Call_PrintsCalleeThenArguments()
  {
    Assert.Equal("(call f 1 2)", Printer.Print(Call("f", Int(1), Int(2))));
    Assert.Equal("(call f)", Printer.Print(Call("f")));
    Assert.Equal("(call f (call g x))", Printer.Print(Call("f", Call("g", Name("x")))));
  }

  [Fact]
  public void Unary_PrintsSymbol()
  {
    Assert.Equal("(- x)", Printer.Print(new UnaryExpression(UnaryOperator.Negate, Name("x"), P)));
    Assert.Equal("(! x)", Printer.Print(new UnaryExpression(UnaryOperator.Not, Name("x"), P)));
  }

  [Fact]
  public void Parenthesized_PrintsAsParenAroundItsInner()
  {
    Assert.Equal("(paren x)", Printer.Print(new ParenthesizedExpression(Name("x"), P)));
    Assert.Equal(
      "(paren (paren (call f)))",
      Printer.Print(new ParenthesizedExpression(new ParenthesizedExpression(Call("f"), P), P)));
  }

  [Fact]
  public void Error_PrintsAsError()
  {
    Assert.Equal("(error)", Printer.Print(new ErrorExpression(P)));
    Assert.Equal("(+ 1 (error))", Printer.Print(Binary(BinaryOperator.Add, Int(1), new ErrorExpression(P))));
  }

  [Fact]
  public void EveryBinaryOperator_PrintsItsSourceSymbol()
  {
    var symbols = new Dictionary<BinaryOperator, string>
    {
      [BinaryOperator.Add] = "+",
      [BinaryOperator.Subtract] = "-",
      [BinaryOperator.Multiply] = "*",
      [BinaryOperator.Divide] = "/",
      [BinaryOperator.Remainder] = "%",
      [BinaryOperator.Concat] = "++",
      [BinaryOperator.Equal] = "==",
      [BinaryOperator.NotEqual] = "!=",
      [BinaryOperator.Less] = "<",
      [BinaryOperator.Greater] = ">",
      [BinaryOperator.LessEqual] = "<=",
      [BinaryOperator.GreaterEqual] = ">=",
      [BinaryOperator.And] = "&&",
      [BinaryOperator.Or] = "||",
      [BinaryOperator.Fallback] = "??",
    };

    // Fails when a new operator is added to the enum without a symbol here.
    Assert.Equal(Enum.GetValues<BinaryOperator>().Length, symbols.Count);
    foreach (var (op, symbol) in symbols)
    {
      Assert.Equal($"({symbol} a b)", Printer.Print(Binary(op, Name("a"), Name("b"))));
    }
  }

  [Fact]
  public void NestedBinary_ShowsGroupingThroughParentheses()
  {
    var expression = Binary(
      BinaryOperator.Add,
      Int(1),
      Binary(BinaryOperator.Multiply, Int(2), Int(3)));

    Assert.Equal("(+ 1 (* 2 3))", Printer.Print(expression));
  }

  [Fact]
  public void Range_PrintsExclusiveOrInclusiveOperator()
  {
    Assert.Equal("(.. 1 n)", Printer.Print(new RangeExpression(Int(1), Name("n"), false, P)));
    Assert.Equal("(..= 1 n)", Printer.Print(new RangeExpression(Int(1), Name("n"), true, P)));
  }

  [Fact]
  public void MapLiteral_PrintsEachEntryAsAPair()
  {
    var map = new MapLiteralExpression([new MapEntry(Str("a"), Int(1), P), new MapEntry(Str("b"), Int(2), P)], P);

    Assert.Equal("(map (\"a\" 1) (\"b\" 2))", Printer.Print(map));
    Assert.Equal("(map)", Printer.Print(new MapLiteralExpression([], P)));
  }

  [Fact]
  public void ListLiteral_PrintsElements()
  {
    Assert.Equal("(list 1 2 3)", Printer.Print(new ListLiteralExpression([Int(1), Int(2), Int(3)], P)));
    Assert.Equal("(list)", Printer.Print(new ListLiteralExpression([], P)));
  }

  [Fact]
  public void Block_PrintsStatements()
  {
    Assert.Equal("(block)", Printer.Print(Block()));
    Assert.Equal("(block 1 2)", Printer.Print(Block(Stmt(Int(1)), Stmt(Int(2)))));
  }

  [Fact]
  public void If_WithAndWithoutElse()
  {
    Assert.Equal("(if c (block 1))", Printer.Print(new IfExpression(Name("c"), Block(Int(1)), null, P)));
    Assert.Equal("(if c (block 1) (block 2))",
      Printer.Print(new IfExpression(Name("c"), Block(Int(1)), Block(Int(2)), P)));
  }

  [Fact]
  public void ElseChain_PrintsAsNestedIfs()
  {
    var chain = new IfExpression(
      Name("a"),
      Block(Int(1)),
      new IfExpression(Name("b"), Block(Int(2)), Block(Int(3)), P),
      P);

    Assert.Equal("(if a (block 1) (if b (block 2) (block 3)))", Printer.Print(chain));
  }

  [Fact]
  public void For_PrintsVariableIterableAndBody()
  {
    var loop = new ForExpression(Name("xs"), "x", P, Block(Call("print", Name("x"))), P);

    Assert.Equal("(for x xs (block (call print x)))", Printer.Print(loop));
  }

  [Fact]
  public void Statements_PrintWithTheirOperatorOrKeyword()
  {
    Assert.Equal("(-> 0 count)", Printer.Print(new BindStatement(Int(0), "count", P, false, P)));
    Assert.Equal("(-> 0 mut count)", Printer.Print(new BindStatement(Int(0), "count", P, true, P)));
    Assert.Equal("(=> 1 count)", Printer.Print(new AssignStatement(Int(1), "count", P, P)));
    Assert.Equal("(while c (block (continue)))",
      Printer.Print(new WhileStatement(Name("c"), Block(new ContinueStatement(P)), P)));
    Assert.Equal("(break)", Printer.Print(new BreakStatement(null, P)));
    Assert.Equal("(break x)", Printer.Print(new BreakStatement(Name("x"), P)));
    Assert.Equal("(call f)", Printer.Print(Stmt(Call("f"))));
  }

  // A name the parser had to make up is empty; it prints as a placeholder
  // that can't be mistaken for a real identifier.
  [Fact]
  public void MissingName_PrintsAsAPlaceholder()
  {
    Assert.Equal("(-> 0 <missing>)", Printer.Print(new BindStatement(Int(0), "", P, false, P)));
    Assert.Equal("(-> 0 mut <missing>)", Printer.Print(new BindStatement(Int(0), "", P, true, P)));
    Assert.Equal("(=> 1 <missing>)", Printer.Print(new AssignStatement(Int(1), "", P, P)));
    Assert.Equal("(for <missing> xs (block))", Printer.Print(new ForExpression(Name("xs"), "", P, Block(), P)));
    Assert.Equal(
      "(fn <missing> ((<missing> int)) none (block))",
      Printer.Print(new FunctionDeclaration("", P, [], [new ParameterDeclaration("", Type("int"), P)], null, Block(), P)));
  }

  [Fact]
  public void Types_PrintAsWrittenInSource()
  {
    Assert.Equal("int", Printer.Print(Type("int")));
    Assert.Equal("[string]", Printer.Print(new ListType(Type("string"), P)));
    Assert.Equal("[[int]]", Printer.Print(new ListType(new ListType(Type("int"), P), P)));
    Assert.Equal("[string: int]", Printer.Print(new MapType(Type("string"), Type("int"), P)));
  }

  [Fact]
  public void FunctionType_PrintsAsWrittenInSource()
  {
    Assert.Equal("fn()", Printer.Print(new FunctionType([], null, P)));
    Assert.Equal("fn(int)", Printer.Print(new FunctionType([Type("int")], null, P)));
    Assert.Equal("fn(int, string): bool",
      Printer.Print(new FunctionType([Type("int"), Type("string")], Type("bool"), P)));
    Assert.Equal("[fn(int): int]", Printer.Print(new ListType(new FunctionType([Type("int")], Type("int"), P), P)));
  }

  [Fact]
  public void Function_WithoutParametersOrReturnType_PrintsEmptyListAndNone()
  {
    var main = new FunctionDeclaration("main", P, [], [], null, Block(), P);

    Assert.Equal("(fn main () none (block))", Printer.Print(main));
  }

  [Fact]
  public void Lambda_PrintsLikeAFunctionWithoutAName()
  {
    var lambda =
      new LambdaExpression([new ParameterDeclaration("x", Type("int"), P)], Type("int"), Block(Name("x")), P);

    Assert.Equal("(lambda ((x int)) int (block x))", Printer.Print(lambda));
    Assert.Equal("(lambda () _ (block))", Printer.Print(new LambdaExpression([], null, Block(), P)));
  }

  [Fact]
  public void Function_WithTypeParameters_PrintsThemAfterTheName()
  {
    var map = new FunctionDeclaration(
      "map",
      P,
      [new TypeParameter("T", P), new TypeParameter("U", P)],
      [new ParameterDeclaration("items", new ListType(Type("T"), P), P)],
      new ListType(Type("U"), P),
      Block(),
      P);

    Assert.Equal("(fn map [T U] ((items [T])) [U] (block))", Printer.Print(map));
  }

  [Fact]
  public void Function_WithAMissingTypeParameterName_PrintsMissing()
  {
    var function = new FunctionDeclaration("f", P, [new TypeParameter("", P)], [], null, Block(), P);

    Assert.Equal("(fn f [<missing>] () none (block))", Printer.Print(function));
  }

  [Fact]
  public void Function_WithSeveralParameters()
  {
    var join = new FunctionDeclaration(
      "join",
      P,
      [],
      [
        new ParameterDeclaration("a", Type("int"), P), new ParameterDeclaration("b", new ListType(Type("string"), P), P)
      ],
      Type("string"),
      Block(),
      P);

    Assert.Equal("(fn join ((a int) (b [string])) string (block))", Printer.Print(join));
  }

  [Fact]
  public void Program_PrintsFunctionsThenStatementsOnePerLine()
  {
    // fn double(n: int): int { n * 2 }
    // 5 >> double >> print
    var doubleFn = new FunctionDeclaration(
      "double",
      P,
      [],
      [new ParameterDeclaration("n", Type("int"), P)],
      Type("int"),
      Block(Binary(BinaryOperator.Multiply, Name("n"), Int(2))),
      P);
    var program = new ProgramNode([], [doubleFn], [], [Stmt(Call("print", Call("double", Int(5))))]);

    Assert.Equal(
      "(fn double ((n int)) int (block (* n 2)))\n(call print (call double 5))",
      Printer.Print(program));
  }

  private static UseName UseName(string text) => new(text, P);

  [Fact]
  public void Use_PrintsItsPathAliasAndItems()
  {
    Assert.Equal("(use strings.split)",
      Printer.Print(new UseDeclaration([UseName("strings"), UseName("split")], null, null, P)));
    Assert.Equal("(use strings.split -> cut)",
      Printer.Print(new UseDeclaration([UseName("strings"), UseName("split")], UseName("cut"), null, P)));
    Assert.Equal("(use strings (trim (split -> s)))",
      Printer.Print(new UseDeclaration(
        [UseName("strings")],
        null,
        [new UseItem(UseName("trim"), null, P), new UseItem(UseName("split"), UseName("s"), P)],
        P)));
  }

  // A name the parser made up has empty text and prints as <missing>.
  [Fact]
  public void UseWithMissingNames_PrintsMissing()
  {
    Assert.Equal("(use strings.<missing>)",
      Printer.Print(new UseDeclaration([UseName("strings"), UseName("")], null, null, P)));
    Assert.Equal("(use strings ((<missing> -> <missing>)))",
      Printer.Print(new UseDeclaration([UseName("strings")], null, [new UseItem(UseName(""), UseName(""), P)], P)));
  }

  [Fact]
  public void Program_PrintsUsesFirst()
  {
    var program = new ProgramNode(
      [new UseDeclaration([UseName("strings"), UseName("lines")], null, null, P)],
      [new FunctionDeclaration("f", P, [], [], null, Block(), P)],
      [],
      [Stmt(Name("x"))]);

    Assert.Equal("(use strings.lines)\n(fn f () none (block))\nx", Printer.Print(program));
  }

  [Fact]
  public void EmptyProgram_PrintsNothing()
  {
    Assert.Equal("", Printer.Print(new ProgramNode([], [], [], [])));
  }

  [Fact]
  public void FizzBuzzFunction_FromTheExample()
  {
    // fn fizz_buzz(n: int): [string] {
    //   1..=n >> for i {
    //     if i % 3 == 0 && i % 5 == 0 { "FizzBuzz" }
    //     else i % 3 == 0 { "Fizz" }
    //     else i % 5 == 0 { "Buzz" }
    //     else { i >> string }
    //   }
    // }
    BinaryExpression DivisibleBy(int d) =>
      Binary(BinaryOperator.Equal, Binary(BinaryOperator.Remainder, Name("i"), Int(d)), Int(0));

    var body = new IfExpression(
      Binary(BinaryOperator.And, DivisibleBy(3), DivisibleBy(5)),
      Block(Str("FizzBuzz")),
      new IfExpression(
        DivisibleBy(3),
        Block(Str("Fizz")),
        new IfExpression(DivisibleBy(5), Block(Str("Buzz")), Block(Call("string", Name("i"))), P),
        P),
      P);
    var fizzBuzz = new FunctionDeclaration(
      "fizz_buzz",
      P,
      [],
      [new ParameterDeclaration("n", Type("int"), P)],
      new ListType(Type("string"), P),
      Block(new ForExpression(new RangeExpression(Int(1), Name("n"), true, P), "i", P, Block(body), P)),
      P);

    Assert.Equal(
      "(fn fizz_buzz ((n int)) [string] (block (for i (..= 1 n) (block "
      + "(if (&& (== (% i 3) 0) (== (% i 5) 0)) (block \"FizzBuzz\") "
      + "(if (== (% i 3) 0) (block \"Fizz\") "
      + "(if (== (% i 5) 0) (block \"Buzz\") (block (call string i)))))))))",
      Printer.Print(fizzBuzz));
  }
}
