using System.Diagnostics;
using System.Runtime.CompilerServices;
using Fors.Lexing;
using Fors.Syntax;

namespace Fors.Parsing;

internal class Parser(IReadOnlyList<Token> tokens, DiagnosticBag diagnostics)
{
  private readonly IReadOnlyList<Token> _tokens = tokens;

  private readonly DiagnosticBag _diagnostics = diagnostics;

  private bool _recovering = false;

  private int _openBrackets = 0;

  private int _current = 0;

  private readonly List<FunctionDeclaration> _functions = [];

  private readonly List<NativeFunctionDeclaration> _nativeFunctions = [];

  private readonly List<UseDeclaration> _uses = [];

  private readonly List<StructDeclaration> _structs = [];

  private readonly List<EnumDeclaration> _enums = [];

  private readonly List<TraitDeclaration> _traits = [];

  private readonly List<ImplDeclaration> _impls = [];

  private readonly List<TestDeclaration> _tests = [];

  private readonly List<TypeAliasDeclaration> _typeAliases = [];

  // How deep a tree may get: each nested expression, type or pattern counts
  // one, and so does each link of a chain built in a loop (`a + b + c`,
  // `f(1)(2)`, `x >> f >> g`), since every later stage walks the tree by
  // recursion. Past it, the file is "nested too deeply", rather than a .NET
  // stack overflow, which can't be caught and ends the process (the editor's
  // server with it). Python stops at 200 nested parentheses.
  internal const int MaxDepth = 1000;

  private int _depth;

  // Thrown past the limit, or when the thread's stack runs short first, and
  // caught in Parse, which reports it once and gives what was parsed.
  private sealed class NestedTooDeeplyException(Token at) : Exception
  {
    public Token At { get; } = at;
  }

  private void Enter()
  {
    if (++_depth > MaxDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
    {
      throw new NestedTooDeeplyException(Peek());
    }
  }

  // One more link of a chain whose earlier links are `links`.
  private void Link(ref int links)
  {
    if (_depth + ++links > MaxDepth)
    {
      throw new NestedTooDeeplyException(Peek());
    }
  }

  public ProgramNode Parse()
  {
    IReadOnlyList<Statement> statements;
    try
    {
      statements = ParseStatements(TokenKind.EOF, topLevel: true);
    }
    catch (NestedTooDeeplyException e)
    {
      _diagnostics.Report($"this is nested too deeply (more than {MaxDepth} levels)", e.At.Span,
        hint: "split it up, binding parts to names");
      statements = [];
    }

    return new ProgramNode([.. _uses], [.. _functions], [.. _nativeFunctions], statements) { Structs = [.. _structs], Enums = [.. _enums], Traits = [.. _traits], Impls = [.. _impls], Tests = [.. _tests], TypeAliases = [.. _typeAliases] };
  }

  private Expression ParsePrimary()
  {
    // `comptime` takes the whole expression after it: `comptime 2..9 >> f`
    if (Check(TokenKind.Comptime))
    {
      var keyword = Advance();
      var inner = ParseExpression();
      return new ComptimeExpression(inner, Span.Join(keyword.Span, inner.Span));
    }

    var t = Peek();
    if (Match(TokenKind.Int))
    {
      // 9223372036854775808 is only a number after a minus (see ParseUnary).
      if ((long)t.Value! == long.MinValue)
      {
        ReportError($"number too large, max is {long.MaxValue}", t.Span);
        return new IntLiteralExpression(0, t.Span);
      }

      return new IntLiteralExpression((long)t.Value!, t.Span);
    }

    if (Match(TokenKind.Float))
    {
      return new FloatLiteralExpression((double)t.Value!, t.Span);
    }

    if (Match(TokenKind.String))
    {
      return new StringLiteralExpression((string)t.Value!, t.Span);
    }

    if (Check(TokenKind.StringStart))
    {
      return ParseInterpolatedString();
    }

    if (Match(TokenKind.True))
    {
      return new BoolLiteralExpression(true, t.Span);
    }

    if (Match(TokenKind.NoneKeyword))
    {
      return new NoneLiteralExpression(t.Span);
    }

    if (Match(TokenKind.False))
    {
      return new BoolLiteralExpression(false, t.Span);
    }

    if (Match(TokenKind.LeftParen))
    {
      _openBrackets++;
      var exp = ParseExpression();

      // `(a, b)`: a tuple, two items or more.
      if (Match(TokenKind.Comma))
      {
        var elements = new List<Expression> { exp };
        elements.AddRange(ParseCommaList(TokenKind.RightParen, ParseExpression));
        var close = Expect(TokenKind.RightParen, "expected ')'");
        _openBrackets--;
        var span = Span.Join(t.Span, close.Span);
        if (elements.Count < 2)
        {
          ReportError("a tuple holds two values or more; '(x)' is just x", span);
        }

        return new TupleExpression(elements, span);
      }

      var right = Expect(TokenKind.RightParen, "expected ')'");
      _openBrackets--;
      return new ParenthesizedExpression(exp, Span.Join(t.Span, right.Span));
    }

    if (Check(TokenKind.LeftBracket))
    {
      return ParseListOrMap();
    }

    if (Match(TokenKind.Identifier))
    {
      return new NameExpression(t.Text, t.Span);
    }

    if (Check(TokenKind.LeftBrace))
    {
      return ParseBlock();
    }

    if (Check(TokenKind.Fn))
    {
      return ParseLambda();
    }

    if (Check(TokenKind.If))
    {
      return ParseIf();
    }

    if (Match(TokenKind.For))
    {
      ReportError("`for` follows a pipe: write `xs >> for x { ... }`", t.Span);
      return new ErrorExpression(t.Span);
    }

    if (Match(TokenKind.Then))
    {
      ReportError("`then` follows a pipe: write `x >> then n { ... }`", t.Span);
      return new ErrorExpression(t.Span);
    }

    if (Match(TokenKind.Match))
    {
      ReportError("`match` follows a pipe: write `x >> match { … }`", t.Span);
      return new ErrorExpression(t.Span);
    }

    if (Match(TokenKind.Error))
    {
      _recovering = true;
      return new ErrorExpression(t.Span);
    }

    ReportError("expected an expression", MissingSpan(t.Span));
    return new ErrorExpression(Span.Empty(MissingSpan(t.Span).Start));
  }

  // "a {x} b": the text parts and the expressions in order, each text part
  // a string literal spanning its token, and empty ones left out.
  private Expression ParseInterpolatedString()
  {
    var start = Advance();
    var parts = new List<Expression>();
    AddText(start);
    while (true)
    {
      // The lexer closes an interpolation left open at the end of a line
      // with an empty StringEnd, having reported it; nothing is missing here.
      if (Check(TokenKind.StringEnd) && Peek().Text == "")
      {
        parts.Add(new ErrorExpression(Span.Empty(Peek().Span.Start)));
      }
      else
      {
        parts.Add(ParseExpression());
      }

      if (Match(TokenKind.StringMiddle))
      {
        AddText(Previous());
        continue;
      }

      var end = Expect(TokenKind.StringEnd, "expected '}' to end the interpolation");
      AddText(end);
      return new InterpolatedStringExpression(parts, Span.Join(start.Span, Previous().Span));
    }

    void AddText(Token token)
    {
      if (token.Value is string { Length: > 0 } text)
      {
        parts.Add(new StringLiteralExpression(text, token.Span));
      }
    }
  }

  private Expression ParseLambda()
  {
    var fnToken = Expect(TokenKind.Fn, "expected 'fn'");
    var (parameters, returnType, body) = ParseFunctionRest(lambda: true);
    return new LambdaExpression(parameters, returnType, body, Span.Join(fnToken.Span, body.Span));
  }

  private Expression ParseListOrMap()
  {
    var open = Expect(TokenKind.LeftBracket, "expected '['");
    _openBrackets++;
    if (Match(TokenKind.Colon))
    {
      var mapClose = Expect(TokenKind.RightBracket, "expected ']' after map literal");
      _openBrackets--;
      return new MapLiteralExpression([], Span.Join(open.Span, mapClose.Span));
    }

    if (Check(TokenKind.RightBracket))
    {
      var listClose = Advance();
      _openBrackets--;
      return new ListLiteralExpression([], Span.Join(open.Span, listClose.Span));
    }

    var first = ParseExpression();
    if (Match(TokenKind.Colon))
    {
      var firstValue = ParseExpression();
      var entries = new List<MapEntry>() { new(first, firstValue, Span.Join(first.Span, firstValue.Span)) };
      if (Match(TokenKind.Comma))
      {
        entries.AddRange(ParseCommaList(TokenKind.RightBracket, ParseMapEntry));
      }

      var mapClose = Expect(TokenKind.RightBracket, "expected ']' after map literal");
      _openBrackets--;
      return new MapLiteralExpression(entries, Span.Join(open.Span, mapClose.Span));
    }

    var elements = new List<Expression>() { first };
    if (Match(TokenKind.Comma))
    {
      elements.AddRange(ParseCommaList(TokenKind.RightBracket, ParseExpression));
    }

    var close = Expect(TokenKind.RightBracket, "expected ']' after list literal");
    _openBrackets--;
    return new ListLiteralExpression(elements, Span.Join(open.Span, close.Span));
  }

  private MapEntry ParseMapEntry()
  {
    var key = ParseExpression();
    _ = Expect(TokenKind.Colon, "expected ':' after key");
    var value = ParseExpression();
    return new MapEntry(key, value, Span.Join(key.Span, value.Span));
  }

  private BlockExpression ParseBlock()
  {
    var t = Expect(TokenKind.LeftBrace, "expected '{'");
    if (IsMissing(t))
    {
      return new BlockExpression([], t.Span);
    }

    var statements = ParseStatements(TokenKind.RightBrace);
    var close = Expect(TokenKind.RightBrace, "expected '}'");
    return new BlockExpression(statements, Span.Join(t.Span, close.Span));
  }

  private Expression ParseIf()
  {
    var t = Expect(TokenKind.If, "expected 'if'");
    return ParseIfRest(t.Span.Start);
  }

  // An else chain is an if nested in the else branch, one level deeper each.
  private Expression ParseIfRest(Position start)
  {
    Enter();
    try
    {
      return ParseIfRestInner(start);
    }
    finally
    {
      _depth--;
    }
  }

  private Expression ParseIfRestInner(Position start)
  {
    var condition = ParseCondition("if");

    // `if value -> name { … }`: run when the value isn't none, with it bound.
    // `if value -> (a, b) { … }` binds it under a hidden name that the
    // then-branch's first statement takes apart, as a tuple parameter is.
    string? bindName = null;
    Span? bindSpan = null;
    TuplePattern? bindPattern = null;
    if (Match(TokenKind.Arrow))
    {
      if (Check(TokenKind.LeftParen))
      {
        bindPattern = ParseTupleTarget();
        bindName = $"{ParameterDeclaration.HiddenPrefix}{++_tupleParameters}";
        bindSpan = bindPattern.Span;
      }
      else
      {
        var bind = Expect(TokenKind.Identifier, "expected an identifier after '->'");
        bindName = bind.Text;
        bindSpan = bind.Span;
      }
    }

    var thenBlock = ParseBlock();
    if (bindPattern is not null)
    {
      thenBlock = thenBlock with
      {
        Statements =
        [
          new TupleBindStatement(new NameExpression(bindName!, bindPattern.Span), bindPattern, false,
            bindPattern.Span) { FromParameter = true },
          .. thenBlock.Statements,
        ],
      };
    }

    Expression? elseExp = null;
    if (Match(TokenKind.Else))
    {
      if (Check(TokenKind.LeftBrace))
      {
        elseExp = ParseBlock();
      }
      else if (Check(TokenKind.If))
      {
        var ifToken = Advance();

        // The fix takes the space after `if` along, when the condition
        // follows on the same line.
        var removed = Peek().Span.Start.Line == ifToken.Span.End.Line
          ? new Span(ifToken.Span.Start, Peek().Span.Start)
          : ifToken.Span;
        ReportError("write 'else x {', not 'else if x {'", ifToken.Span,
          [new DiagnosticFix("Remove 'if'", [new TextChange(removed, "")])]);
        elseExp = ParseIfRest(ifToken.Span.Start);
      }
      else
      {
        elseExp = ParseIfRest(Peek().Span.Start);
      }
    }

    return new IfExpression(condition, thenBlock, elseExp, new Span(start, (elseExp?.Span ?? thenBlock.Span).End),
      bindName, bindSpan) { BindPattern = bindPattern };
  }

  private Expression ParseExpression()
  {
    Enter();
    try
    {
      return ParseOr();
    }
    finally
    {
      _depth--;
    }
  }

  private Expression ParseMultiplicative()
  {
    var left = ParseUnary();
    var links = 0;
    while (Check(TokenKind.Star, TokenKind.Slash, TokenKind.Percent))
    {
      Link(ref links);
      var op = Advance();
      var right = ParseUnary();
      left = new BinaryExpression(ToBinaryOperator(op.Kind), left, right, Span.Join(left.Span, right.Span));
    }

    return left;
  }

  private Expression ParseAdditive()
  {
    var left = ParseMultiplicative();
    var links = 0;
    while (Check(TokenKind.Plus, TokenKind.Minus, TokenKind.PlusPlus))
    {
      Link(ref links);
      var op = Advance();
      var right = ParseMultiplicative();
      left = new BinaryExpression(ToBinaryOperator(op.Kind), left, right, Span.Join(left.Span, right.Span));
    }

    return left;
  }

  private Expression ParseUnary()
  {
    // The smallest int, -9223372036854775808, whose digits alone are one
    // past the largest: the minus belongs to the literal.
    if (Check(TokenKind.Minus) && Peek(1) is { Kind: TokenKind.Int, Value: long.MinValue })
    {
      var minus = Advance();
      var digits = Advance();
      return new IntLiteralExpression(long.MinValue, Span.Join(minus.Span, digits.Span));
    }

    if (Check(TokenKind.Minus, TokenKind.Bang))
    {
      var op = Advance();
      Enter();
      try
      {
        var operand = ParseUnary();
        return new UnaryExpression(ToUnaryOperator(op.Kind), operand, Span.Join(op.Span, operand.Span));
      }
      finally
      {
        _depth--;
      }
    }

    return ParseCall();
  }

  private Expression ParseRange()
  {
    var left = ParseAdditive();
    if (Check(TokenKind.DotDot, TokenKind.DotDotEqual))
    {
      var op = Advance();
      // Nothing that can start a value after it: an endless range, `1..`.
      if (Check(TokenKind.Terminator, TokenKind.EOF, TokenKind.Pipe, TokenKind.QuestionPipe,
            TokenKind.QuestionQuestion, TokenKind.RightParen, TokenKind.RightBracket, TokenKind.RightBrace,
            TokenKind.Comma, TokenKind.Arrow, TokenKind.FatArrow, TokenKind.Colon))
      {
        if (op.Kind == TokenKind.DotDotEqual)
        {
          ReportError("an endless range has no end to include: write '1..'", op.Span);
        }

        return new EndlessRangeExpression(left, Span.Join(left.Span, op.Span));
      }

      var right = ParseAdditive();
      return new RangeExpression(left, right, op.Kind == TokenKind.DotDotEqual, Span.Join(left.Span, right.Span));
    }

    return left;
  }

  private Expression ParsePipe()
  {
    return ParsePipeTail(ParseRange());
  }

  // The stages of a flow, left to right: `>> f`, `>> for x { … }`, `>> then
  // x { … }`, and `?? fallback`, which is a stage too, so `best ?? 0 >> print`
  // prints the int and `xs >> get(k) ?? 0 >> double` falls back before
  // doubling. A fallback is an operand (`a ?? (b >> f)` needs the parentheses).
  private Expression ParsePipeTail(Expression left)
  {
    var links = 0;
    while (true)
    {
      if (Check(TokenKind.QuestionQuestion, TokenKind.Pipe, TokenKind.QuestionPipe))
      {
        Link(ref links);
      }

      if (Match(TokenKind.QuestionQuestion))
      {
        // A jump as the fallback leaves the loop or function when the value
        // is none, as Kotlin's `?: return` does.
        Expression fallback;
        if (Check(TokenKind.Continue, TokenKind.Break, TokenKind.Return))
        {
          var jump = Check(TokenKind.Continue) ? ParseContinue()
            : Check(TokenKind.Break) ? ParseBreak()
            : ParseReturn();
          fallback = new JumpExpression(jump, jump.Span);
        }
        else
        {
          fallback = ParseRange();
        }

        left = new BinaryExpression(BinaryOperator.Fallback, left, fallback, Span.Join(left.Span, fallback.Span));
        continue;
      }

      if (Match(TokenKind.Pipe))
      {
        left = ParsePipeStage(left);
        continue;
      }

      // `x >> f?`: the stage's value, passed on unless it is an Err or none.
      if (Check(TokenKind.Question))
      {
        var question = Advance();
        left = new TryExpression(left, Span.Join(left.Span, question.Span));
        continue;
      }

      // `?>>`: the stage gets a stand-in for the value, and the whole is
      // none when the value is.
      if (Match(TokenKind.QuestionPipe))
      {
        var stage = ParsePipeStage(new PipedValueExpression(left.Span));
        left = new OptionalPipeExpression(left, stage, Span.Join(left.Span, stage.Span));
        continue;
      }

      return left;
    }
  }

  private static bool IsPlaceholder(Expression argument) =>
    argument is NameExpression { Name: "_" } or NamedArgumentExpression { Value: NameExpression { Name: "_" } };

  // The stage after `>>` or `?>>`, with `left` as its input: a call (the
  // input as its first argument), `for x { … }` or `then x { … }`.
  private Expression ParsePipeStage(Expression left)
  {
    if (Match(TokenKind.With))
    {
      return ParseWith(left);
    }

    if (Match(TokenKind.For))
    {
      if (Check(TokenKind.LeftParen))
      {
        var pattern = ParseTupleTarget();
        var body = ParseBlock();
        left = new ForExpression(left, "", pattern.Span, body, Span.Join(left.Span, body.Span)) { Pattern = pattern };
      }
      else
      {
        var name = Expect(TokenKind.Identifier, "expected an identifier after 'for'");
        var body = ParseBlock();
        left = new ForExpression(left, name.Text, name.Span, body, Span.Join(left.Span, body.Span));
      }
    }
    else if (Match(TokenKind.Then))
    {
      if (Check(TokenKind.LeftParen))
      {
        var pattern = ParseTupleTarget();
        var body = ParseBlock();
        left = new ThenExpression(left, "", pattern.Span, body, Span.Join(left.Span, body.Span)) { Pattern = pattern };
      }
      else
      {
        var name = Expect(TokenKind.Identifier, "expected an identifier after 'then'");
        var body = ParseBlock();
        left = new ThenExpression(left, name.Text, name.Span, body, Span.Join(left.Span, body.Span));
      }
    }
    else if (Check(TokenKind.LeftParen) && IsFanOut())
    {
      // `x >> (f, g)`: each stage gets the value; the results make a tuple.
      _ = Advance();
      _openBrackets++;
      var stages = ParseCommaList(TokenKind.RightParen, () => ParsePipeStage(new PipedValueExpression(left.Span)));
      var close = Expect(TokenKind.RightParen, "expected ')'");
      _openBrackets--;
      if (stages.Count < 2)
      {
        ReportError("a fan-out has two stages or more; '>> (f)' is just '>> f'", Span.Join(left.Span, close.Span));
      }

      left = new FanOutExpression(left, stages, Span.Join(left.Span, close.Span));
    }
    else if (Match(TokenKind.Match))
    {
      left = ParseMatch(left, Previous().Span);
    }
    else
    {
      var right = ParseCall(pipeTarget: true);

      // `_` among the arguments says where the value goes, instead of first.
      if (right is CallExpression { Arguments: var arguments } withHoles && arguments.Any(IsPlaceholder))
      {
        var stand = new PipedValueExpression(left.Span);
        var filled = arguments.Select(a => a switch
        {
          NameExpression { Name: "_" } => stand,
          NamedArgumentExpression { Value: NameExpression { Name: "_" } } named => named with { Value = stand },
          _ => a,
        }).ToList();
        var stage = withHoles with { Arguments = filled, Span = Span.Join(left.Span, right.Span), IsPiped = true };
        left = new PlaceholderPipeExpression(left, stage, stage.Span);
      }
      else if (right is CallExpression ce)
      {
        left = ce with { Arguments = [left, .. ce.Arguments], Span = Span.Join(left.Span, right.Span), IsPiped = true };
      }
      else if (right is NameExpression or FieldExpression)
      {
        left = new CallExpression(right, [left], Span.Join(left.Span, right.Span), IsPiped: true);
      }
      else
      {
        ReportError("expected a function name or call after '>>'", Span.Empty(right.Span.Start));
        left = new ErrorExpression(Span.Join(left.Span, right.Span));
      }
    }

    return left;
  }

  // Whether the `(` coming starts a fan-out, `(f, g)`: a comma inside it,
  // outside any inner bracket. Without one, `x >> (f)` stays a call of the
  // parenthesized callee, as before.
  private bool IsFanOut()
  {
    var depth = 0;
    for (var i = 0; ; i++)
    {
      var kind = Peek(i).Kind;
      switch (kind)
      {
        case TokenKind.EOF:
          return false;
        case TokenKind.LeftParen or TokenKind.LeftBracket or TokenKind.LeftBrace:
          depth++;
          break;
        case TokenKind.RightParen or TokenKind.RightBracket or TokenKind.RightBrace:
          depth--;
          if (depth == 0)
          {
            return false;
          }

          break;
        case TokenKind.Comma when depth == 1:
          return true;
      }
    }
  }

  private Expression ParseComparison()
  {
    var left = ParsePipe();
    if (Check(TokenKind.Greater, TokenKind.GreaterEqual, TokenKind.Less, TokenKind.LessEqual, TokenKind.EqualEqual,
          TokenKind.BangEqual))
    {
      var op = Advance();
      var right = ParsePipe();
      return new BinaryExpression(ToBinaryOperator(op.Kind), left, right, Span.Join(left.Span, right.Span));
    }

    return left;
  }

  private Expression ParseAnd()
  {
    var left = ParseComparison();
    var links = 0;
    while (Check(TokenKind.AmpAmp))
    {
      Link(ref links);
      var op = Advance();
      var right = ParseComparison();
      left = new BinaryExpression(ToBinaryOperator(op.Kind), left, right, Span.Join(left.Span, right.Span));
    }

    return left;
  }

  private Expression ParseOr()
  {
    var left = ParseAnd();
    var links = 0;
    while (Check(TokenKind.BarBar))
    {
      Link(ref links);
      var op = Advance();
      var right = ParseAnd();
      left = new BinaryExpression(ToBinaryOperator(op.Kind), left, right, Span.Join(left.Span, right.Span));
    }

    return left;
  }

  // pipeTarget: the target of a pipe stage, where a `?` belongs to the
  // whole stage (`x >> f(1)?`), so the pipe takes it after the rewrite.
  private Expression ParseCall(bool pipeTarget = false)
  {
    var exp = ParsePrimary();
    var links = 0;
    while (Check(TokenKind.LeftParen, TokenKind.Dot) || (Check(TokenKind.With) && Peek(1).Kind == TokenKind.LeftParen)
           || (!pipeTarget && Check(TokenKind.Question)))
    {
      Link(ref links);
      var t = Advance();
      if (t.Kind == TokenKind.Question)
      {
        exp = new TryExpression(exp, Span.Join(exp.Span, t.Span));
      }
      else if (t.Kind == TokenKind.With)
      {
        exp = ParseWith(exp);
      }
      else if (t.Kind == TokenKind.Dot)
      {
        // `pair.0`: a tuple's item, by its place.
        var identifier = Check(TokenKind.Int)
          ? Advance()
          : Expect(TokenKind.Identifier, "expected an identifier after '.'");
        exp = new FieldExpression(exp, identifier.Text, Span.Join(exp.Span, identifier.Span));
      }
      else
      {
        _openBrackets++;
        var args = ParseCommaList(TokenKind.RightParen, ParseArgument);
        var close = Expect(TokenKind.RightParen, "expected ')'");
        _openBrackets--;
        exp = new CallExpression(exp, args, Span.Join(exp.Span, close.Span));
      }
    }

    return exp;
  }

  // An argument, or `name: value` for a struct's field, or `..value` (with
  // `without(…)`) spreading another struct's fields.
  private Expression ParseArgument()
  {
    if (Check(TokenKind.DotDot))
    {
      var dots = Advance();
      var spread = ParseExpression();
      var without = ParseWithout();
      return new SpreadExpression(spread, without, Span.Join(dots.Span, Previous().Span));
    }

    if (Check(TokenKind.Identifier) && Peek(1).Kind == TokenKind.Colon)
    {
      var name = Advance();
      _ = Advance();
      var value = ParseExpression();
      return new NamedArgumentExpression(name.Text, name.Span, value, Span.Join(name.Span, value.Span));
    }

    return ParseExpression();
  }

  // `without(a, b)` after a spread or an embedded struct; none without one.
  // `without` is a name everywhere else.
  private IReadOnlyList<UseName> ParseWithout()
  {
    if (!(Check(TokenKind.Identifier) && Peek().Text == "without" && Peek(1).Kind == TokenKind.LeftParen))
    {
      return [];
    }

    _ = Advance();
    _ = Advance();
    _openBrackets++;
    var names = ParseCommaList(TokenKind.RightParen, () =>
    {
      var name = Expect(TokenKind.Identifier, "expected a field's name");
      return new UseName(name.Text, name.Span);
    });
    _ = Expect(TokenKind.RightParen, "expected ')'");
    _openBrackets--;
    return [.. names.Where(n => n.Text != "")];
  }

  // `with(x: 1, y: 2)` after its target, the `with` already consumed.
  private Expression ParseWith(Expression target)
  {
    var open = Expect(TokenKind.LeftParen, "expected '(' after 'with'");
    IReadOnlyList<Expression> args = [];
    if (!IsMissing(open))
    {
      _openBrackets++;
      args = ParseCommaList(TokenKind.RightParen, ParseArgument);
      _ = Expect(TokenKind.RightParen, "expected ')'");
      _openBrackets--;
    }

    return new WithExpression(target, args, Span.Join(target.Span, Previous().Span));
  }

  // `struct Point { x: int, y: int = 0 }`, fields separated by commas or
  // line breaks.
  private StructDeclaration ParseStruct()
  {
    var structToken = Expect(TokenKind.Struct, "expected 'struct'");
    var name = Expect(TokenKind.Identifier, "expected a struct name");
    var typeParameters = ParseTypeParameters();
    var derives = Match(TokenKind.Colon) ? ParseTraitList() : [];
    var fields = new List<FieldDeclaration>();
    var embeds = new List<EmbedDeclaration>();
    var open = Expect(TokenKind.LeftBrace, "expected '{' after the struct's name");
    if (!IsMissing(open))
    {
      while (true)
      {
        while (Match(TokenKind.Terminator) || Match(TokenKind.Comma))
        {
        }

        if (Check(TokenKind.RightBrace) || IsAtEnd())
        {
          break;
        }

        var fieldAttributes = ParseAttributes();
        if (Check(TokenKind.RightBrace))
        {
          if (fieldAttributes.Count > 0)
          {
            _diagnostics.Report("an attribute goes before a field", fieldAttributes[0].Span);
          }

          break;
        }

        if (Check(TokenKind.DotDot))
        {
          if (fieldAttributes.Count > 0)
          {
            _diagnostics.Report("an attribute goes on a field, not on fields copied in", fieldAttributes[0].Span);
          }

          var dots = Advance();
          var embedded = ParseType();
          var without = ParseWithout();
          if (embedded is NamedType named)
          {
            embeds.Add(new EmbedDeclaration(named, without, fields.Count, Span.Join(dots.Span, Previous().Span)));
          }
          else
          {
            _diagnostics.Report("only a struct's fields can be copied in: write ..Name", embedded.Span);
          }

          if (!Check(TokenKind.Comma, TokenKind.Terminator, TokenKind.RightBrace))
          {
            ReportError("expected ',' or a new line after a field", Peek().Span);
            break;
          }

          continue;
        }

        var fieldName = Expect(TokenKind.Identifier, "expected a field name");
        if (IsMissing(fieldName))
        {
          break;
        }

        _ = Expect(TokenKind.Colon, "expected ':' after the field's name");
        var type = ParseType();
        var value = Match(TokenKind.Equal) ? ParseExpression() : null;
        fields.Add(new FieldDeclaration(fieldName.Text, fieldName.Span, type, value,
          Span.Join(fieldName.Span, value?.Span ?? type.Span)) { Attributes = fieldAttributes });
        if (!Check(TokenKind.Comma, TokenKind.Terminator, TokenKind.RightBrace))
        {
          ReportError("expected ',' or a new line after a field", Peek().Span);
          break;
        }
      }
    }

    _ = Expect(TokenKind.RightBrace, "expected '}'");
    return new StructDeclaration(name.Text, name.Span, fields, Span.Join(structToken.Span, Previous().Span))
    {
      TypeParameters = typeParameters,
      Derives = derives,
      Embeds = embeds,
    };
  }

  // `enum Shape { Circle(int), Rect(int, int), Empty }`, cases separated by
  // commas or line breaks; a case without values has no parentheses.
  private EnumDeclaration ParseEnum()
  {
    var enumToken = Expect(TokenKind.Enum, "expected 'enum'");
    var name = Expect(TokenKind.Identifier, "expected an enum name");
    var typeParameters = ParseTypeParameters();
    var derives = Match(TokenKind.Colon) ? ParseTraitList() : [];
    var cases = new List<EnumCase>();
    var open = Expect(TokenKind.LeftBrace, "expected '{' after the enum's name");
    if (!IsMissing(open))
    {
      while (true)
      {
        while (Match(TokenKind.Terminator) || Match(TokenKind.Comma))
        {
        }

        if (Check(TokenKind.RightBrace) || IsAtEnd())
        {
          break;
        }

        var caseAttributes = ParseAttributes();
        if (Check(TokenKind.RightBrace))
        {
          if (caseAttributes.Count > 0)
          {
            _diagnostics.Report("an attribute goes before a case", caseAttributes[0].Span);
          }

          break;
        }

        var caseName = Expect(TokenKind.Identifier, "expected a case name");
        if (IsMissing(caseName))
        {
          break;
        }

        var types = new List<TypeNode>();
        var names = new List<ValueName?>();
        if (Match(TokenKind.LeftParen))
        {
          _openBrackets++;
          if (Check(TokenKind.RightParen))
          {
            ReportError($"a case without values has no parentheses: write '{caseName.Text}'",
              Span.Join(Previous().Span, Peek().Span));
          }
          else
          {
            // `width: int` names the value; a case names all its values or none.
            types.AddRange(ParseCommaList(TokenKind.RightParen, () =>
            {
              if (Check(TokenKind.Identifier) && Peek(1).Kind == TokenKind.Colon)
              {
                var valueName = Advance();
                Advance();
                names.Add(new ValueName(valueName.Text, valueName.Span));
              }
              else
              {
                names.Add(null);
              }

              return ParseType();
            }));
          }

          _ = Expect(TokenKind.RightParen, "expected ')'");
          _openBrackets--;
        }

        IReadOnlyList<ValueName>? valueNames = null;
        if (names.Count > 0 && names.Any(n => n is not null))
        {
          if (names.Any(n => n is null))
          {
            ReportError("a case names all its values or none",
              Span.Join(caseName.Span, Previous().Span));
          }
          else
          {
            valueNames = [.. names.Select(n => n!)];
            foreach (var twice in valueNames.GroupBy(n => n.Text).Where(g => g.Count() > 1))
            {
              _diagnostics.Report($"'{twice.Key}' is named twice in '{caseName.Text}'", twice.Last().Span);
            }
          }
        }

        cases.Add(new EnumCase(caseName.Text, caseName.Span, types, Span.Join(caseName.Span, Previous().Span))
        {
          ValueNames = valueNames,
          Attributes = caseAttributes,
        });
        if (!Check(TokenKind.Comma, TokenKind.Terminator, TokenKind.RightBrace))
        {
          ReportError("expected ',' or a new line after a case", Peek().Span);
          break;
        }
      }
    }

    _ = Expect(TokenKind.RightBrace, "expected '}'");
    return new EnumDeclaration(name.Text, name.Span, cases, Span.Join(enumToken.Span, Previous().Span))
    {
      TypeParameters = typeParameters,
      Derives = derives,
    };
  }

  // After `>> match`: `{`, then arms, each a pattern and a block, on lines of
  // their own or one after another.
  private MatchExpression ParseMatch(Expression value, Span keyword)
  {
    var open = Expect(TokenKind.LeftBrace, "expected '{' after 'match'");
    var arms = new List<MatchArm>();
    if (!IsMissing(open))
    {
      while (true)
      {
        while (Match(TokenKind.Terminator))
        {
        }

        if (Check(TokenKind.RightBrace) || IsAtEnd())
        {
          break;
        }

        // Every round consumes a pattern or stops.
        if (ParsePattern() is not { } pattern)
        {
          SkipToClosingBrace();
          break;
        }

        var body = ParseBlock();
        arms.Add(new MatchArm(pattern, body, Span.Join(pattern.Span, body.Span)));
      }
    }

    _ = Expect(TokenKind.RightBrace, "expected '}' to end the match");
    return new MatchExpression(value, keyword, arms, Span.Join(value.Span, Previous().Span));
  }

  // `_`, a name, a literal (a negative int too), or a case with patterns for
  // its values; null, reported, when none starts here. With `alternatives`,
  // several of them between `|`s, `Red | Green`, are an OrPattern; a `|` may
  // end a line or start the next one.
  private Pattern? ParsePattern(bool alternatives = true)
  {
    Enter();
    try
    {
      var first = ParsePatternInner();
      if (first is null || !alternatives || !Check(TokenKind.Bar))
      {
        return first;
      }

      var all = new List<Pattern> { first };
      while (Match(TokenKind.Bar))
      {
        all.Add(ParsePatternInner() ?? new WildcardPattern(Span.Empty(Previous().Span.End)));
      }

      return new OrPattern(all, Span.Join(first.Span, all[^1].Span));
    }
    finally
    {
      _depth--;
    }
  }

  private Pattern? ParsePatternInner()
  {
    var t = Peek();
    if (Match(TokenKind.Identifier))
    {
      if (t.Text == "_")
      {
        return new WildcardPattern(t.Span);
      }

      var name = t.Text;
      var nameSpan = t.Span;
      while (Check(TokenKind.Dot) && Peek(1).Kind == TokenKind.Identifier)
      {
        _ = Advance();
        var part = Advance();
        name += "." + part.Text;
        nameSpan = Span.Join(nameSpan, part.Span);
      }

      var last = name[(name.LastIndexOf('.') + 1)..];
      if (!char.IsAsciiLetterUpper(last[0]))
      {
        if (name.Contains('.'))
        {
          ReportError($"'{last}' isn't a case: cases start with a capital letter", nameSpan);
        }

        return new BindingPattern(name, nameSpan);
      }

      IReadOnlyList<Pattern>? arguments = null;
      if (Match(TokenKind.LeftParen))
      {
        _openBrackets++;
        arguments = ParseCommaList(TokenKind.RightParen, () =>
        {
          // `width: w`, the value of that name
          if (Check(TokenKind.Identifier) && Peek(1).Kind == TokenKind.Colon)
          {
            var valueName = Advance();
            Advance();
            var inner = ParsePattern() ?? new WildcardPattern(Span.Empty(Previous().Span.End));
            return new NamedPattern(valueName.Text, valueName.Span, inner, Span.Join(valueName.Span, inner.Span));
          }

          return ParsePattern() ?? new WildcardPattern(Span.Empty(Previous().Span.End));
        });
        _ = Expect(TokenKind.RightParen, "expected ')'");
        _openBrackets--;
      }

      return new CasePattern(name, nameSpan, arguments, Span.Join(nameSpan, Previous().Span));
    }

    if (Match(TokenKind.LeftParen))
    {
      _openBrackets++;
      var elements = ParseCommaList(TokenKind.RightParen,
        () => ParsePattern() ?? new WildcardPattern(Span.Empty(Previous().Span.End)));
      var close = Expect(TokenKind.RightParen, "expected ')'");
      _openBrackets--;
      var span = Span.Join(t.Span, close.Span);
      if (elements.Count < 2)
      {
        ReportError("a tuple pattern holds two patterns or more", span);
      }

      return new TuplePattern(elements, span);
    }

    if (Match(TokenKind.LeftBracket))
    {
      return ParseListPattern(t);
    }

    if (Match(TokenKind.Int))
    {
      if ((long)t.Value! == long.MinValue)
      {
        ReportError($"number too large, max is {long.MaxValue}", t.Span);
      }

      return new LiteralPattern(new IntLiteralExpression((long)t.Value!, t.Span), t.Span);
    }

    if (Check(TokenKind.Minus) && Peek(1).Kind == TokenKind.Int)
    {
      _ = Advance();
      var number = Advance();
      var span = Span.Join(t.Span, number.Span);
      // -9223372036854775808's digits read as long.MinValue, which is the value
      return new LiteralPattern(
        new IntLiteralExpression((long)number.Value! == long.MinValue ? long.MinValue : -(long)number.Value!, span), span);
    }

    // Rounding makes a float rarely equal to what is written (0.1 + 0.2 is
    // not 0.3), so floats aren't patterns; the arm is reported and taken as
    // `_`.
    if (Check(TokenKind.Float) || (Check(TokenKind.Minus) && Peek(1).Kind == TokenKind.Float))
    {
      _ = Match(TokenKind.Minus);
      var number = Advance();
      var span = Span.Join(t.Span, number.Span);
      ReportError("a float can't be a pattern; compare it with '==' or '<' in an if instead", span);
      return new WildcardPattern(span);
    }

    if (Match(TokenKind.String))
    {
      return new LiteralPattern(new StringLiteralExpression((string)t.Value!, t.Span), t.Span);
    }

    if (Match(TokenKind.True, TokenKind.False))
    {
      return new LiteralPattern(new BoolLiteralExpression(t.Kind == TokenKind.True, t.Span), t.Span);
    }

    if (Match(TokenKind.NoneKeyword))
    {
      return new LiteralPattern(new NoneLiteralExpression(t.Span), t.Span);
    }

    ReportError("expected a pattern: a case, a literal, a list, a name or '_'", MissingSpan(t.Span));
    return null;
  }

  // `[a, b]`, `[first, ..rest]`, `[..init, last]`, `[]`: patterns for the
  // items, with at most one `..` (binding the items between, as a list, when
  // a name follows it).
  private ListPattern ParseListPattern(Token open)
  {
    _openBrackets++;
    var prefix = new List<Pattern>();
    var suffix = new List<Pattern>();
    RestPattern? rest = null;
    _ = ParseCommaList<object?>(TokenKind.RightBracket, () =>
    {
      if (Check(TokenKind.DotDot))
      {
        var dots = Advance();
        var restName = Check(TokenKind.Identifier) ? Advance() : null;
        var restSpan = restName is null ? dots.Span : Span.Join(dots.Span, restName.Span);
        if (rest is not null)
        {
          ReportError("a list pattern has one '..' at most", restSpan);
        }
        else if (restName is not null && char.IsAsciiLetterUpper(restName.Text[0]))
        {
          ReportError($"'..{restName.Text}' binds the items between as a list, so it takes a name, not a case",
            restName.Span);
        }
        else
        {
          var name = restName is null || restName.Text == "_" ? null : restName.Text;
          rest = new RestPattern(name, restName?.Span ?? dots.Span, restSpan);
        }

        return null;
      }

      var item = ParsePattern() ?? new WildcardPattern(Span.Empty(Previous().Span.End));
      (rest is null ? prefix : suffix).Add(item);
      return null;
    });
    var close = Expect(TokenKind.RightBracket, "expected ']'");
    _openBrackets--;
    return new ListPattern(prefix, rest, suffix, Span.Join(open.Span, close.Span));
  }

  // `(a, b)`, `(k, _)`, `(a, (b, c))`, where a tuple is taken apart without
  // a match: only names, `_` and tuples of them, since nothing could happen
  // to a value that doesn't fit. The `(` is the next token.
  private TuplePattern ParseTupleTarget()
  {
    var pattern = (TuplePattern)ParsePattern(alternatives: false)!;
    CheckTupleTarget(pattern);
    return pattern;
  }

  // After `-> (a, b)` or `=> (a, b)`, a flow may go on with `>>`: its value
  // is the tuple of the names, `(a, b)`, read again, as `-> x >> f` goes on
  // with `x`. Null when it doesn't go on, or when a `_` left a value out
  // (reported).
  private Expression? TupleFlowGoesOn(TuplePattern pattern)
  {
    if (!Check(TokenKind.Pipe, TokenKind.QuestionPipe))
    {
      return null;
    }

    return TupleOfNames(pattern);
  }

  private Expression? TupleOfNames(Pattern pattern)
  {
    switch (pattern)
    {
      case BindingPattern { Name: var name } binding when name != "" && !name.Contains('.'):
        return new NameExpression(name, binding.Span);
      case TuplePattern tuple:
      {
        var elements = new List<Expression>();
        foreach (var element in tuple.Elements)
        {
          if (TupleOfNames(element) is not { } value)
          {
            return null;
          }

          elements.Add(value);
        }

        return new TupleExpression(elements, tuple.Span);
      }
      case WildcardPattern wildcard:
        ReportError("a flow goes on with the names a tuple was taken apart into, so '_' can't leave one out here",
          wildcard.Span);
        return null;
      default:
        return null;
    }
  }

  private void CheckTupleTarget(TuplePattern pattern)
  {
    foreach (var element in pattern.Elements)
    {
      switch (element)
      {
        case TuplePattern inner:
          CheckTupleTarget(inner);
          break;
        case BindingPattern { Name: var name } when name.Contains('.'):
        case CasePattern or LiteralPattern or ListPattern or OrPattern:
          ReportError("only names, '_' and tuples of them take a tuple apart here; use a match for anything else",
            element.Span);
          break;
      }
    }
  }

  // Skips the rest of a broken match up to its `}`, which is left for the
  // caller, counting the blocks inside.
  private void SkipToClosingBrace()
  {
    var depth = 0;
    while (!IsAtEnd() && !(depth == 0 && Check(TokenKind.RightBrace)))
    {
      var t = Advance();
      if (t.Kind == TokenKind.LeftBrace)
      {
        depth++;
      }
      else if (t.Kind == TokenKind.RightBrace)
      {
        depth--;
      }
    }
  }

  // A `?` after a type makes it optional, binding to the nearest type, so
  // `fn(int): int?` returns an `int?` and `[int?]` holds them; `[int]?` is
  // an optional list.
  private TypeNode ParseType()
  {
    Enter();
    try
    {
      var type = ParseTypeWithoutQuestion();
      var links = 0;
      // `int??` lexes as one `??`, which in a type is two `?`s (and is `int?`).
      while (Check(TokenKind.Question, TokenKind.QuestionQuestion))
      {
        Link(ref links);
        var question = Advance();
        type = new OptionalType(type, Span.Join(type.Span, question.Span));
        if (question.Kind == TokenKind.QuestionQuestion)
        {
          type = new OptionalType(type, Span.Join(type.Span, question.Span));
        }
      }

      return type;
    }
    finally
    {
      _depth--;
    }
  }

  private TypeNode ParseTypeWithoutQuestion()
  {
    var t = Peek();
    if (Match(TokenKind.NoneKeyword))
    {
      return new NamedType("none", t.Span);
    }

    if (Match(TokenKind.Identifier))
    {
      // A struct from another module: `common.Point`.
      var name = t.Text;
      var span = t.Span;
      while (Check(TokenKind.Dot) && Peek(1).Kind == TokenKind.Identifier)
      {
        _ = Advance();
        var part = Advance();
        name += "." + part.Text;
        span = Span.Join(span, part.Span);
      }

      // A generic struct's type arguments: `LogLine[int]`.
      if (!Check(TokenKind.LeftBracket))
      {
        return new NamedType(name, span);
      }

      _ = Advance();
      _openBrackets++;
      var arguments = ParseCommaList(TokenKind.RightBracket, ParseType);
      var close = Expect(TokenKind.RightBracket, "expected ']'");
      _openBrackets--;
      return new NamedType(name, Span.Join(span, close.Span), arguments);
    }

    if (Match(TokenKind.LeftBracket))
    {
      var first = ParseType();
      if (Match(TokenKind.Colon))
      {
        var value = ParseType();
        var mapClose = Expect(TokenKind.RightBracket, "expected ']'");
        return new MapType(first, value, Span.Join(t.Span, mapClose.Span));
      }

      var listClose = Expect(TokenKind.RightBracket, "expected ']'");
      return new ListType(first, Span.Join(t.Span, listClose.Span));
    }

    // `(int, string)` is a tuple type; `(fn(int): int)?` groups a type.
    if (Match(TokenKind.LeftParen))
    {
      _openBrackets++;
      var elements = ParseCommaList(TokenKind.RightParen, ParseType);
      var trailingComma = Previous().Kind == TokenKind.Comma;
      var close = Expect(TokenKind.RightParen, "expected ')'");
      _openBrackets--;
      var span = Span.Join(t.Span, close.Span);
      return elements.Count switch
      {
        0 => ReportedType("a tuple type holds two types or more", span),
        1 when !trailingComma => elements[0],
        1 => ReportedType("a tuple type holds two types or more", span),
        _ => new TupleType(elements, span),
      };
    }

    if (Check(TokenKind.Fn))
    {
      var fnToken = Advance();
      _ = Expect(TokenKind.LeftParen, "expected '(' after 'fn'");
      _openBrackets++;
      var parameters = ParseCommaList(TokenKind.RightParen, ParseType);
      var fnClose = Expect(TokenKind.RightParen, "expected ')'");
      _openBrackets--;
      TypeNode? returnType = null;
      if (Match(TokenKind.Colon))
      {
        returnType = ParseType();
      }

      return new FunctionType(parameters, returnType, Span.Join(fnToken.Span, returnType?.Span ?? fnClose.Span));
    }

    ReportError("expected a type", MissingSpan(t.Span));
    return new ErrorType(Span.Empty(MissingSpan(t.Span).Start));
  }

  private TypeNode ReportedType(string message, Span span)
  {
    ReportError(message, span);
    return new ErrorType(span);
  }

  private FunctionDeclaration ParseFunction()
  {
    var fnToken = Expect(TokenKind.Fn, "expected 'fn'");
    var name = Expect(TokenKind.Identifier, "expected a function name");
    var typeParameters = ParseTypeParameters();
    var (parameters, returnType, body) = ParseFunctionRest();
    return new FunctionDeclaration(name.Text, name.Span, typeParameters, parameters, returnType, body,
      Span.Join(fnToken.Span, body.Span));
  }

  private NativeFunctionDeclaration ParseNativeFunction()
  {
    var nativeToken = Expect(TokenKind.Native, "expected 'native'");
    _ = Expect(TokenKind.Fn, "expected 'fn' after 'native'");
    var name = Expect(TokenKind.Identifier, "expected a function name");
    var typeParameters = ParseTypeParameters();
    var (parameters, returnType) = ParseParametersAndReturnType();
    RefuseTupleParameters(parameters);
    return new NativeFunctionDeclaration(name.Text, typeParameters, parameters, returnType,
      Span.Join(nativeToken.Span, Previous().Span));
  }

  private IReadOnlyList<TypeParameter> ParseTypeParameters()
  {
    // Consume the '[' token, if found
    if (!Match(TokenKind.LeftBracket))
    {
      return [];
    }

    _openBrackets++;
    var typeParameters = ParseCommaList(TokenKind.RightBracket, ParseTypeParameter);
    _ = Expect(TokenKind.RightBracket, "expected ']'");
    _openBrackets--;

    // A name given twice is reported and the repeat dropped, so every later
    // stage sees each name once.
    var seen = new HashSet<string>();
    var unique = new List<TypeParameter>();
    foreach (var parameter in typeParameters)
    {
      if (parameter.Name == "" || seen.Add(parameter.Name))
      {
        unique.Add(parameter);
      }
      else
      {
        _diagnostics.Report($"'{parameter.Name}' is a type parameter already", parameter.Span);
      }
    }

    return unique;
  }

  private TypeParameter ParseTypeParameter()
  {
    var name = Expect(TokenKind.Identifier, "expected a type parameter name");
    var constraints = Match(TokenKind.Colon) ? ParseTraitList() : [];
    return new TypeParameter(name.Text, name.Span) { Constraints = constraints };
  }

  // After a `:`: one trait or several joined by `+`, `Show + Ordered`.
  private IReadOnlyList<NamedType> ParseTraitList()
  {
    var traits = new List<NamedType> { ParseTraitName() };
    while (Match(TokenKind.Plus))
    {
      traits.Add(ParseTraitName());
    }

    return traits;
  }

  // A trait's name, through a module's when it comes from one: `shapes.Show`.
  private NamedType ParseTraitName()
  {
    var first = Expect(TokenKind.Identifier, "expected a trait's name");
    var name = first.Text;
    while (!IsMissing(first) && Check(TokenKind.Dot) && Peek(1).Kind == TokenKind.Identifier)
    {
      _ = Advance();
      name += "." + Advance().Text;
    }

    return new NamedType(name, IsMissing(first) ? first.Span : Span.Join(first.Span, Previous().Span));
  }

  // `trait Show { fn show(value: Self): string }`: the functions, one per
  // line, without bodies.
  private TraitDeclaration ParseTrait()
  {
    var traitToken = Expect(TokenKind.Trait, "expected 'trait'");
    var name = Expect(TokenKind.Identifier, "expected a trait name");
    var functions = new List<TraitFunction>();
    var open = Expect(TokenKind.LeftBrace, "expected '{' after the trait's name");
    if (!IsMissing(open))
    {
      while (true)
      {
        while (Match(TokenKind.Terminator))
        {
        }

        if (Check(TokenKind.RightBrace) || IsAtEnd())
        {
          break;
        }

        var traitAttributes = ParseAttributes();
        if (!Check(TokenKind.Fn))
        {
          ReportError("a trait holds only functions: 'fn name(value: Self): type'", Peek().Span);
          break;
        }

        var fnToken = Advance();
        var functionName = Expect(TokenKind.Identifier, "expected a function name");
        var (parameters, returnType) = ParseParametersAndReturnType();
        FunctionDeclaration? defaultBody = null;
        if (!Check(TokenKind.LeftBrace))
        {
          RefuseTupleParameters(parameters);
        }
        else
        {
          var body = WithTupleParameters(parameters, ParseBlock());
          var self = new TypeParameter("Self", functionName.Span)
          {
            Constraints = [new NamedType(name.Text, name.Span)],
          };
          defaultBody = new FunctionDeclaration(functionName.Text, functionName.Span, [self], parameters, returnType,
            body, Span.Join(fnToken.Span, Previous().Span));
        }

        functions.Add(new TraitFunction(functionName.Text, functionName.Span, parameters, returnType,
          Span.Join(fnToken.Span, Previous().Span)) { Default = defaultBody, Attributes = traitAttributes });
        if (!Check(TokenKind.Terminator, TokenKind.RightBrace))
        {
          ReportError("expected a new line after a trait's function", Peek().Span);
          break;
        }
      }
    }

    _ = Expect(TokenKind.RightBrace, "expected '}'");
    return new TraitDeclaration(name.Text, name.Span, functions, Span.Join(traitToken.Span, Previous().Span));
  }

  // `impl Show for Point { fn show(p: Point): string { … } }`.
  private ImplDeclaration ParseImpl()
  {
    var implToken = Expect(TokenKind.Impl, "expected 'impl'");
    var typeParameters = ParseTypeParameters();
    var trait = ParseTraitName();
    _ = Expect(TokenKind.For, "expected 'for' after the trait's name: impl Show for Point");
    var type = ParseType();
    var functions = new List<FunctionDeclaration>();
    var open = Expect(TokenKind.LeftBrace, "expected '{' after the type");
    if (!IsMissing(open))
    {
      while (true)
      {
        while (Match(TokenKind.Terminator))
        {
        }

        if (Check(TokenKind.RightBrace) || IsAtEnd())
        {
          break;
        }

        var implAttributes = ParseAttributes();
        if (!Check(TokenKind.Fn))
        {
          ReportError("an impl holds only the trait's functions", Peek().Span);
          break;
        }

        var implFunction = ParseFunction();
        functions.Add(implFunction with { Attributes = [.. implFunction.Attributes, .. implAttributes] });
        if (!Check(TokenKind.Terminator, TokenKind.RightBrace))
        {
          ReportError("expected a new line after a function", Peek().Span);
          break;
        }
      }
    }

    _ = Expect(TokenKind.RightBrace, "expected '}'");
    return new ImplDeclaration(trait, type, functions, Span.Join(implToken.Span, Previous().Span))
    {
      TypeParameters = typeParameters,
    };
  }

  // A lambda may leave a parameter's type out, for the type checker to work
  // out; a declared function always writes it.
  private ParameterDeclaration ParseParameter(bool lambda)
  {
    var attributes = ParseAttributes();
    // `comptime handler: F`: a value known while compiling (see
    // ParameterDeclaration.IsComptime); a lambda's parameters can't be
    if (Check(TokenKind.Comptime))
    {
      var keyword = Advance();
      if (lambda)
      {
        ReportError("only a declared function's parameter can be comptime", keyword.Span);
      }

      return ParseParameterAfterAttributes(lambda, attributes) with { IsComptime = !lambda, ComptimeSpan = keyword.Span };
    }

    return ParseParameterAfterAttributes(lambda, attributes);
  }

  private ParameterDeclaration ParseParameterAfterAttributes(bool lambda, IReadOnlyList<AttributeNode> attributes)
  {
    if (Check(TokenKind.LeftParen))
    {
      return ParseTupleParameter(lambda, attributes);
    }

    var name = Expect(TokenKind.Identifier, "expected a parameter name");
    if (lambda && !IsMissing(name) && !Check(TokenKind.Colon))
    {
      return new ParameterDeclaration(name.Text, new InferredType(Span.Empty(name.Span.End)), name.Span)
      {
        Attributes = attributes,
      };
    }

    _ = Expect(TokenKind.Colon, "expected ':' after parameter name");
    var type = ParseType();
    return new ParameterDeclaration(name.Text, type, Span.Join(name.Span, type.Span)) { Attributes = attributes };
  }

  // `(id, count)` or `(id, count): (int, int)`: a tuple taken apart as it
  // comes in, under a hidden name the body's first statements take apart
  // (see WithTupleParameters).
  private ParameterDeclaration ParseTupleParameter(bool lambda, IReadOnlyList<AttributeNode> attributes)
  {
    var pattern = ParseTupleTarget();
    var name = $"{ParameterDeclaration.HiddenPrefix}{++_tupleParameters}";
    if (lambda && !Check(TokenKind.Colon))
    {
      return new ParameterDeclaration(name, new InferredType(Span.Empty(pattern.Span.End)), pattern.Span)
      {
        Attributes = attributes,
        Pattern = pattern,
      };
    }

    _ = Expect(TokenKind.Colon, "expected ':' after the parameter's tuple");
    var type = ParseType();
    return new ParameterDeclaration(name, type, Span.Join(pattern.Span, type.Span))
    {
      Attributes = attributes,
      Pattern = pattern,
    };
  }

  private int _tupleParameters;

  // The body, starting by taking apart each parameter written as a tuple.
  private static BlockExpression WithTupleParameters(IReadOnlyList<ParameterDeclaration> parameters,
    BlockExpression body)
  {
    var binds = parameters.Where(p => p.Pattern is not null)
      .Select(p => (Statement)new TupleBindStatement(new NameExpression(p.Name, p.Pattern!.Span), p.Pattern, false,
        p.Pattern.Span) { FromParameter = true })
      .ToList();
    return binds.Count == 0 ? body : body with { Statements = [.. binds, .. body.Statements] };
  }

  // A declaration without a body (a native function, a trait's function)
  // has nothing to take a tuple apart in.
  private void RefuseTupleParameters(IReadOnlyList<ParameterDeclaration> parameters)
  {
    foreach (var parameter in parameters.Where(p => p.Pattern is not null))
    {
      ReportError("only a function with a body takes a tuple apart in its parameters; give the parameter a name",
        parameter.Pattern!.Span);
    }
  }

  private (IReadOnlyList<ParameterDeclaration> Parameters, TypeNode? ReturnType) ParseParametersAndReturnType(
    bool lambda = false)
  {
    var open = Expect(TokenKind.LeftParen, "expected '('");
    IReadOnlyList<ParameterDeclaration> parameters = [];
    if (!IsMissing(open))
    {
      _openBrackets++;
      parameters = ParseCommaList(TokenKind.RightParen, () => ParseParameter(lambda));
      _ = Expect(TokenKind.RightParen, "expected ')'");
      _openBrackets--;
    }

    TypeNode? returnType = null;
    if (Match(TokenKind.Colon))
    {
      returnType = ParseType();
    }

    return (parameters, returnType);
  }

  private (IReadOnlyList<ParameterDeclaration> Parameters, TypeNode? ReturnType, BlockExpression Body)
    ParseFunctionRest(bool lambda = false)
  {
    var (parameters, returnType) = ParseParametersAndReturnType(lambda);
    var body = WithTupleParameters(parameters, ParseBlock());
    return (parameters, returnType, body);
  }

  private void ParseStatement(List<Statement> statements)
  {
    if (Check(TokenKind.While))
    {
      statements.Add(ParseWhile());
      return;
    }

    if (Check(TokenKind.Continue))
    {
      statements.Add(ParseContinue());
      return;
    }

    if (Check(TokenKind.Break))
    {
      statements.Add(ParseBreak());
      return;
    }

    if (Check(TokenKind.Return))
    {
      statements.Add(ParseReturn());
      return;
    }

    var exp = ParseExpression();
    while (true)
    {
      Token name;
      if (Match(TokenKind.Arrow))
      {
        // `-> pub name` for a module's value; `pub` and `mut` don't mix, since
        // another file can't see a value change.
        var isPublic = Match(TokenKind.Pub);
        if (isPublic && _blocks > 0)
        {
          ReportError("'pub' only goes on a module's top-level names", Previous().Span);
          isPublic = false;
        }

        var mutable = Match(TokenKind.Mut);
        if (mutable && (isPublic || Check(TokenKind.Pub)))
        {
          ReportError("a pub value can't be mut", Previous().Span);
          _ = Match(TokenKind.Pub);
        }

        if (Check(TokenKind.LeftParen))
        {
          if (isPublic)
          {
            ReportError("a pub value is bound to one name", Previous().Span);
          }

          var pattern = ParseTupleTarget();
          statements.Add(new TupleBindStatement(exp, pattern, mutable, Span.Join(exp.Span, pattern.Span)));
          if (TupleFlowGoesOn(pattern) is not { } value)
          {
            return;
          }

          exp = ParsePipeTail(value);
          continue;
        }

        name = Expect(TokenKind.Identifier, "expected identifier after '->'");
        TypeNode? type = !IsMissing(name) && Match(TokenKind.Colon) ? ParseType() : null;
        statements.Add(new BindStatement(exp, name.Text, name.Span, mutable,
          Span.Join(exp.Span, type?.Span ?? name.Span), type) { IsPublic = isPublic });
      }
      else if (Match(TokenKind.FatArrow))
      {
        if (Check(TokenKind.LeftParen))
        {
          var targets = ParseTupleTarget();
          statements.Add(new TupleAssignStatement(exp, targets, Span.Join(exp.Span, targets.Span)));
          if (TupleFlowGoesOn(targets) is not { } value)
          {
            return;
          }

          exp = ParsePipeTail(value);
          continue;
        }

        name = Expect(TokenKind.Identifier, "expected identifier after '=>'");
        var fields = new List<(string Name, Span Span)>();
        while (!IsMissing(name) && Match(TokenKind.Dot))
        {
          var field = Expect(TokenKind.Identifier, "expected a field name after '.'");
          fields.Add((field.Text, field.Span));
        }

        var end = fields.Count > 0 ? fields[^1].Span : name.Span;
        statements.Add(new AssignStatement(exp, name.Text, name.Span, Span.Join(exp.Span, end),
          fields.Count > 0 ? fields : null));
        if (fields.Count > 0)
        {
          return;
        }
      }
      else
      {
        statements.Add(new ExpressionStatement(exp, exp.Span));
        return;
      }

      if (IsMissing(name) || !Check(TokenKind.Pipe, TokenKind.QuestionPipe))
      {
        return;
      }

      exp = ParsePipeTail(new NameExpression(name.Text, name.Span));
    }
  }

  private Statement ParseContinue()
  {
    var continueToken = Expect(TokenKind.Continue, "expected 'continue'");
    return new ContinueStatement(continueToken.Span);
  }

  private Statement ParseBreak()
  {
    var breakToken = Expect(TokenKind.Break, "expected 'break'");
    var value = ParseOptionalValue();
    return new BreakStatement(value, Span.Join(breakToken.Span, value?.Span ?? breakToken.Span));
  }

  private Statement ParseReturn()
  {
    var returnToken = Expect(TokenKind.Return, "expected 'return'");
    var value = ParseOptionalValue();
    return new ReturnStatement(value, Span.Join(returnToken.Span, value?.Span ?? returnToken.Span));
  }

  // The value after `break` or `return`: there is one unless the statement
  // ends there. The arrows are in the list so `break -> x` leaves the `->`
  // over ("expected end of line") rather than asking for an expression; the
  // flow operators and closing brackets because a jump can be a fallback,
  // `x ?? return >> f ?? return` or `(x ?? continue)`, and none of them can
  // start a value.
  private Expression? ParseOptionalValue()
  {
    return Check(TokenKind.Terminator, TokenKind.RightBrace, TokenKind.EOF, TokenKind.Arrow, TokenKind.FatArrow,
      TokenKind.Pipe, TokenKind.QuestionPipe, TokenKind.QuestionQuestion, TokenKind.RightParen, TokenKind.RightBracket,
      TokenKind.Comma, TokenKind.StringMiddle, TokenKind.StringEnd)
      ? null
      : ParseExpression();
  }

  private Statement ParseWhile()
  {
    var whileToken = Expect(TokenKind.While, "expected 'while'");
    var cond = ParseCondition("while");
    var body = ParseBlock();
    return new WhileStatement(cond, body, Span.Join(whileToken.Span, body.Span));
  }

  private Expression ParseCondition(string keyword)
  {
    if (Check(TokenKind.LeftBrace))
    {
      ReportError($"expected a condition after '{keyword}'", Peek().Span);
      return new ErrorExpression(Span.Empty(Peek().Span.Start));
    }

    return ParseExpression();
  }

  // How many blocks the parser is inside, for `-> pub`, which only a
  // module's top-level bind takes.
  private int _blocks;

  private IReadOnlyList<Statement> ParseStatements(TokenKind stop, bool topLevel = false)
  {
    if (!topLevel)
    {
      _blocks++;
    }

    try
    {
      return ParseStatementsInner(stop, topLevel);
    }
    finally
    {
      if (!topLevel)
      {
        _blocks--;
      }
    }
  }

  // `@Name` or `@a.Name(field: value, …)`, as many as stand there, with the
  // line breaks between them and after the last.
  private List<AttributeNode> ParseAttributes()
  {
    var attributes = new List<AttributeNode>();
    while (Check(TokenKind.At))
    {
      var at = Advance();
      var first = Expect(TokenKind.Identifier, "expected an attribute's name after '@'");
      var name = first.Text;
      var nameSpan = first.Span;
      while (Check(TokenKind.Dot) && Peek(1).Kind == TokenKind.Identifier)
      {
        _ = Advance();
        var part = Advance();
        name += "." + part.Text;
        nameSpan = Span.Join(nameSpan, part.Span);
      }

      IReadOnlyList<Expression> arguments = [];
      if (Match(TokenKind.LeftParen))
      {
        _openBrackets++;
        arguments = ParseCommaList(TokenKind.RightParen, ParseArgument);
        _ = Expect(TokenKind.RightParen, "expected ')'");
        _openBrackets--;
      }

      if (!IsMissing(first))
      {
        attributes.Add(new AttributeNode(name, nameSpan, arguments, Span.Join(at.Span, Previous().Span)));
      }

      while (Match(TokenKind.Terminator))
      {
      }
    }

    return attributes;
  }

  private int[] Counts(List<Statement> statements) =>
  [
    _functions.Count, _nativeFunctions.Count, _structs.Count, _enums.Count, _traits.Count, _impls.Count,
    _typeAliases.Count, _tests.Count, statements.Count,
  ];

  // Gives the attributes to the declaration parsed since `counts` were
  // taken; anything else can't take them.
  private void Attach(List<AttributeNode> attributes, int[] counts, List<Statement> statements)
  {
    if (attributes.Count == 0)
    {
      return;
    }

    static bool Grew<T>(List<T> list, int count) => list.Count == count + 1;

    if (Grew(_functions, counts[0]))
    {
      _functions[^1] = _functions[^1] with { Attributes = [.. _functions[^1].Attributes, .. attributes] };
    }
    else if (Grew(_nativeFunctions, counts[1]))
    {
      _nativeFunctions[^1] = _nativeFunctions[^1] with { Attributes = [.. _nativeFunctions[^1].Attributes, .. attributes] };
    }
    else if (Grew(_structs, counts[2]))
    {
      _structs[^1] = _structs[^1] with { Attributes = [.. _structs[^1].Attributes, .. attributes] };
    }
    else if (Grew(_enums, counts[3]))
    {
      _enums[^1] = _enums[^1] with { Attributes = [.. _enums[^1].Attributes, .. attributes] };
    }
    else if (Grew(_traits, counts[4]))
    {
      _traits[^1] = _traits[^1] with { Attributes = [.. _traits[^1].Attributes, .. attributes] };
    }
    else if (Grew(_impls, counts[5]))
    {
      _impls[^1] = _impls[^1] with { Attributes = [.. _impls[^1].Attributes, .. attributes] };
    }
    else if (Grew(_typeAliases, counts[6]))
    {
      _typeAliases[^1] = _typeAliases[^1] with { Attributes = [.. _typeAliases[^1].Attributes, .. attributes] };
    }
    else if (Grew(_tests, counts[7]))
    {
      _tests[^1] = _tests[^1] with { Attributes = [.. _tests[^1].Attributes, .. attributes] };
    }
    else if (Grew(statements, counts[8]) && statements[^1] is LocalFunctionStatement local)
    {
      statements[^1] = local with
      {
        Function = local.Function with { Attributes = [.. local.Function.Attributes, .. attributes] },
      };
    }
    else
    {
      _diagnostics.Report("an attribute goes before a declaration (a function, struct, enum, trait, impl, type or test)",
        Span.Join(attributes[0].Span, attributes[^1].Span));
    }
  }

  private IReadOnlyList<Statement> ParseStatementsInner(TokenKind stop, bool topLevel)
  {
    var statements = new List<Statement>();
    // attributes read before the item the next round parses, and how much
    // of everything there was then
    (List<AttributeNode> Attributes, int[] Counts)? pending = null;
    while (true)
    {
      while (Match(TokenKind.Terminator))
      {
      }

      if (pending is { } attached)
      {
        Attach(attached.Attributes, attached.Counts, statements);
        pending = null;
      }

      if (Check(stop) || IsAtEnd())
      {
        break;
      }

      // the item after them is parsed in this round, and they go on it at
      // the start of the next (or after the loop)
      if (Check(TokenKind.At))
      {
        var attributes = ParseAttributes();
        pending = (attributes, Counts(statements));
        if (Check(stop) || IsAtEnd())
        {
          break;
        }
      }

      if (ClosesEnclosingBracket(stop))
      {
        break;
      }

      if (Check(TokenKind.Pub))
      {
        // `pub fn`, `pub struct` and `pub enum`: what other files may use.
        var pub = Advance();
        if (!Check(TokenKind.Fn, TokenKind.Struct, TokenKind.Enum, TokenKind.Trait, TokenKind.Use)
            && !IsTypeAliasStart())
        {
          ReportError("'pub' goes before 'fn', 'struct', 'enum', 'trait', 'type' or 'use', or after '->' in a bind",
            pub.Span);
        }
        else if (!topLevel)
        {
          ReportError("'pub' only goes on a module's top-level names", pub.Span);
          _ = Check(TokenKind.Fn) ? ParseFunction() : Check(TokenKind.Struct) ? ParseStruct()
            : Check(TokenKind.Use) ? ParseUse() : Check(TokenKind.Trait) ? ParseTrait()
            : IsTypeAliasStart() ? ParseTypeAlias() : (object)ParseEnum();
        }
        else if (IsTypeAliasStart())
        {
          var declaration = ParseTypeAlias();
          _typeAliases.Add(declaration with { IsPublic = true, Span = Span.Join(pub.Span, declaration.Span) });
        }
        else if (Check(TokenKind.Trait))
        {
          var declaration = ParseTrait();
          _traits.Add(declaration with { IsPublic = true, Span = Span.Join(pub.Span, declaration.Span) });
        }
        else if (Check(TokenKind.Use))
        {
          // `pub use common.report`: passes the names on.
          var use = ParseUse();
          _uses.Add(use with { IsPublic = true, Span = Span.Join(pub.Span, use.Span) });
        }
        else if (Check(TokenKind.Fn))
        {
          var function = ParseFunction();
          _functions.Add(function with { IsPublic = true, Span = Span.Join(pub.Span, function.Span) });
        }
        else if (Check(TokenKind.Struct))
        {
          var declaration = ParseStruct();
          _structs.Add(declaration with { IsPublic = true, Span = Span.Join(pub.Span, declaration.Span) });
        }
        else
        {
          var declaration = ParseEnum();
          _enums.Add(declaration with { IsPublic = true, Span = Span.Join(pub.Span, declaration.Span) });
        }
      }
      else if (Check(TokenKind.Fn) && Peek(1).Kind == TokenKind.Identifier)
      {
        if (topLevel)
        {
          _functions.Add(ParseFunction());
        }
        else
        {
          var function = ParseFunction();
          statements.Add(new LocalFunctionStatement(function, function.Span));
        }
      }
      else if (Check(TokenKind.Native))
      {
        if (topLevel)
        {
          _nativeFunctions.Add(ParseNativeFunction());
        }
        else
        {
          ReportError("native functions can only be declared at the top level", Peek().Span);
          _ = ParseNativeFunction();
        }
      }
      else if (Check(TokenKind.Struct))
      {
        if (topLevel)
        {
          _structs.Add(ParseStruct());
        }
        else
        {
          ReportError("structs can only be declared at the top level", Peek().Span);
          _ = ParseStruct();
        }
      }
      else if (Check(TokenKind.Enum))
      {
        if (topLevel)
        {
          _enums.Add(ParseEnum());
        }
        else
        {
          ReportError("enums can only be declared at the top level", Peek().Span);
          _ = ParseEnum();
        }
      }
      else if (Check(TokenKind.Trait))
      {
        if (topLevel)
        {
          _traits.Add(ParseTrait());
        }
        else
        {
          ReportError("traits can only be declared at the top level", Peek().Span);
          _ = ParseTrait();
        }
      }
      else if (Check(TokenKind.Impl))
      {
        if (topLevel)
        {
          _impls.Add(ParseImpl());
        }
        else
        {
          ReportError("impls can only be written at the top level", Peek().Span);
          _ = ParseImpl();
        }
      }
      else if (IsTypeAliasStart())
      {
        if (topLevel)
        {
          _typeAliases.Add(ParseTypeAlias());
        }
        else
        {
          ReportError("type aliases can only be declared at the top level", Peek().Span);
          _ = ParseTypeAlias();
        }
      }
      else if (IsTestStart())
      {
        if (topLevel)
        {
          _tests.Add(ParseTest());
        }
        else
        {
          ReportError("tests can only be declared at the top level", Peek().Span);
          _ = ParseTest();
        }
      }
      else if (Check(TokenKind.Use))
      {
        if (topLevel)
        {
          _uses.Add(ParseUse());
        }
        else
        {
          ReportError("'use' can only be declared at the top level", Peek().Span);
          _ = ParseUse();
        }
      }
      else
      {
        ParseStatement(statements);
      }

      if (Match(TokenKind.Terminator) || Check(stop))
      {
        _recovering = false;
      }
      else if (ClosesEnclosingBracket(stop))
      {
        break;
      }
      else
      {
        ReportError(Check(TokenKind.Equal)
          ? "unexpected '='. Use '->' to bind, '=>' to reassign or '==' to compare"
          : Check(TokenKind.Bar)
            ? "unexpected '|': write '||' for 'or' (a single '|' only separates a match arm's patterns)"
            : "expected end of line", Peek().Span);
        Synchronize(stop);
      }
    }

    if (pending is { } last)
    {
      Attach(last.Attributes, last.Counts, statements);
    }

    return [.. statements];
  }

  // `test "name" { … }`: the word `test` before a text, which nothing else
  // can be (two values never stand side by side).
  private bool IsTestStart() =>
    Check(TokenKind.Identifier) && Peek().Text == "test"
                                 && Peek(1).Kind is TokenKind.String or TokenKind.StringStart;

  // `type Grid = …`: the word `type` before a name, which nothing else can
  // be (two names never stand side by side), so `type` stays a name
  // everywhere else.
  private bool IsTypeAliasStart() =>
    Check(TokenKind.Identifier) && Peek().Text == "type" && Peek(1).Kind == TokenKind.Identifier;

  private TypeAliasDeclaration ParseTypeAlias()
  {
    var keyword = Advance();
    var name = Expect(TokenKind.Identifier, "expected a type alias's name");
    var typeParameters = ParseTypeParameters();
    _ = Expect(TokenKind.Equal, "expected '=' after the type alias's name");
    var type = ParseType();
    return new TypeAliasDeclaration(name.Text, name.Span, type, Span.Join(keyword.Span, Previous().Span))
    {
      TypeParameters = typeParameters,
    };
  }

  private TestDeclaration ParseTest()
  {
    var keyword = Advance();
    var name = "";
    var nameSpan = Peek().Span;
    if (Check(TokenKind.String))
    {
      var token = Advance();
      name = (string)token.Value!;
      nameSpan = token.Span;
    }
    else
    {
      // an interpolated name: parsed as a value, so its tokens are used up
      var value = ParseExpression();
      nameSpan = value.Span;
      ReportError("a test's name is plain text, without '{…}' in it", value.Span);
    }

    var body = ParseBlock();
    return new TestDeclaration(name, nameSpan, body, Span.Join(keyword.Span, Previous().Span));
  }

  private UseDeclaration ParseUse()
  {
    var useToken = Expect(TokenKind.Use, "expected 'use'");
    var name = Expect(TokenKind.Identifier, "expected an identifier after 'use'");
    var path = new List<UseName>([new UseName(name.Text, name.Span)]);
    while (Check(TokenKind.Dot))
    {
      _ = Advance();
      if (Check(TokenKind.LeftBrace))
      {
        break;
      }

      var n = Expect(TokenKind.Identifier, "expected an identifier after '.'");
      path.Add(new UseName(n.Text, n.Span));
    }

    if (Check(TokenKind.LeftBrace) && Previous().Kind == TokenKind.Dot)
    {
      _ = Advance();
      var items = ParseCommaList(TokenKind.RightBrace, ParseUseItem);
      _ = Match(TokenKind.Terminator);
      var close = Expect(TokenKind.RightBrace, "expected '}'");
      return new UseDeclaration(path, null, items, Span.Join(useToken.Span, close.Span));
    }

    UseName? alias = null;
    if (Match(TokenKind.Arrow))
    {
      var aliasToken = Expect(TokenKind.Identifier, "expected an identifier after '->'");
      alias = new UseName(aliasToken.Text, aliasToken.Span);
    }

    return new UseDeclaration(path, alias, null, Span.Join(useToken.Span, Previous().Span));
  }

  private UseItem ParseUseItem()
  {
    var name = Expect(TokenKind.Identifier, "expected a name in 'use'");
    UseName? alias = null;
    if (Match(TokenKind.Arrow))
    {
      var aliasToken = Expect(TokenKind.Identifier, "expected an identifier after '->'");
      alias = new UseName(aliasToken.Text, aliasToken.Span);
    }

    return new UseItem(new UseName(name.Text, name.Span), alias, Span.Join(name.Span, Previous().Span));
  }

  private IReadOnlyList<T> ParseCommaList<T>(TokenKind stop, Func<T> parseItem)
  {
    var items = new List<T>();
    if (Check(stop))
    {
      return [.. items];
    }

    while (true)
    {
      items.Add(parseItem());
      if (!Match(TokenKind.Comma))
      {
        break;
      }

      if (Check(stop))
      {
        break;
      }
    }

    return [.. items];
  }

  private void Synchronize(TokenKind stop)
  {
    var depth = 0;
    while (!IsAtEnd())
    {
      if (depth == 0 && (Check(stop) || Check(TokenKind.Terminator)))
      {
        break;
      }

      var t = Advance();
      if (t.Kind == TokenKind.LeftBrace)
      {
        depth++;
      }
      else if (t.Kind == TokenKind.RightBrace && depth > 0)
      {
        depth--;
      }
    }

    _ = Match(TokenKind.Terminator);
    _recovering = false;
  }

  private bool ClosesEnclosingBracket(TokenKind stop)
  {
    return stop == TokenKind.RightBrace && _openBrackets > 0 &&
           (Check(TokenKind.RightParen) || Check(TokenKind.RightBracket));
  }

  private Token Peek(int offset = 0) =>
    _current + offset > (_tokens.Count - 1) ? _tokens[^1] : _tokens[_current + offset];

  private Token Previous() => _current == 0 ? _tokens[_current] : _tokens[_current - 1];

  private bool IsAtEnd() => Peek().Kind == TokenKind.EOF;

  private Token Advance()
  {
    var t = Peek();
    if (IsAtEnd())
    {
      return t;
    }

    _current++;
    return t;
  }

  // Spans, so that the parser's many checks allocate nothing.
  private bool Check(params ReadOnlySpan<TokenKind> kinds) => IsOneOf(Peek().Kind, kinds);

  private bool Match(params ReadOnlySpan<TokenKind> kinds)
  {
    var t = Peek();
    if (!IsOneOf(t.Kind, kinds))
    {
      return false;
    }

    _ = Advance();
    return true;
  }

  private static bool IsOneOf(TokenKind kind, ReadOnlySpan<TokenKind> kinds)
  {
    foreach (var k in kinds)
    {
      if (k == kind)
      {
        return true;
      }
    }

    return false;
  }

  private Token Expect(TokenKind kind, string message)
  {
    if (Check(kind))
    {
      return Advance();
    }

    // a keyword where a name goes (`trait: unknown`) says so
    if (kind == TokenKind.Identifier && Lexer.Keywords.ContainsKey(Peek().Text))
    {
      message = $"{message} ('{Peek().Text}' is a keyword, so it can't be a name)";
    }

    ReportError(message, MissingSpan(Peek().Span));
    return new Token(kind, "", null, Span.Empty(Previous().Span.End));
  }

  private Span MissingSpan(Span found)
  {
    var previous = Previous();
    return found.Start.Line > previous.Span.End.Line
      ? Span.Empty(previous.Span.End)
      : found;
  }

  // Silent while recovering, and for what the lexer's error token causes
  // (something missing there, or the token itself), which it reported; an
  // error about something already parsed before it is still reported.
  private void ReportError(string message, Span span, IReadOnlyList<DiagnosticFix>? fixes = null)
  {
    var causedByErrorToken = Check(TokenKind.Error)
                             && (span.Start.Index == span.End.Index || span.Start.Index >= Peek().Span.Start.Index);
    if (!_recovering && !causedByErrorToken)
    {
      _diagnostics.Report(message, span, fixes: fixes);
    }

    _recovering = true;
  }

  private static bool IsMissing(Token token)
  {
    return string.IsNullOrEmpty(token.Text);
  }

  private static BinaryOperator ToBinaryOperator(TokenKind kind) => kind switch
  {
    TokenKind.AmpAmp => BinaryOperator.And,
    TokenKind.BarBar => BinaryOperator.Or,
    TokenKind.BangEqual => BinaryOperator.NotEqual,
    TokenKind.EqualEqual => BinaryOperator.Equal,
    TokenKind.Greater => BinaryOperator.Greater,
    TokenKind.GreaterEqual => BinaryOperator.GreaterEqual,
    TokenKind.Less => BinaryOperator.Less,
    TokenKind.LessEqual => BinaryOperator.LessEqual,
    TokenKind.Minus => BinaryOperator.Subtract,
    TokenKind.Percent => BinaryOperator.Remainder,
    TokenKind.Plus => BinaryOperator.Add,
    TokenKind.PlusPlus => BinaryOperator.Concat,
    TokenKind.Slash => BinaryOperator.Divide,
    TokenKind.Star => BinaryOperator.Multiply,
    _ => throw new UnreachableException($"not a binary operator: {kind}"),
  };

  private static UnaryOperator ToUnaryOperator(TokenKind kind) => kind switch
  {
    TokenKind.Minus => UnaryOperator.Negate,
    TokenKind.Bang => UnaryOperator.Not,
    _ => throw new UnreachableException($"not a unary operator: {kind}"),
  };
}
