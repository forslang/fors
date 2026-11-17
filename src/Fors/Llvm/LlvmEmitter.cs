using System.Globalization;
using System.Text;
using Fors.Syntax;

namespace Fors.Llvm;

// The LLVM experiment: a checked program written as textual LLVM IR, which
// clang compiles and links with the Rust runtime (runtime/). It covers what
// covers ints, bools, arithmetic (checked for overflow, as the VM's),
// comparisons, locals and top-level variables, if, while, `a..b >> for i
// { … }` as a statement, functions and print, and text: literals, `++`,
// interpolation, `string`, `==`, `length` and printing it. Anything else is
// reported as not supported yet. The VM stays the reference: a program
// must print exactly what the VM prints, and fail with the same errors.
//
// Each local is an alloca in its function's entry block, which LLVM's
// mem2reg turns into registers; top-level variables are globals, which
// functions read and write as the VM's do; a value is an LLVM operand (a
// register or a constant) and its kind.
//
// Text is a pointer to one block: a header of two i64s, its reference count
// and its length in bytes, then its UTF-8 bytes. A literal is a constant of
// that shape whose count is -1, never changed or freed; the runtime makes
// any other text, and its functions borrow their arguments.
//
// Texts are reference counted. An expression of text gives a reference of
// its own: a new text from the runtime has the count 1, reading a variable
// retains, and a literal needs nothing, since retaining and releasing it do
// nothing. Whatever takes the value gives that reference up: a bind hands it
// to the variable, `=>` releases the variable's old text, `++`, `==`,
// `length`, `print` and calls release their arguments after using them (a
// function only borrows its parameters), and a text thrown away is
// released. A variable's text is released when its block ends, or when a
// `break`, `continue` or `return` leaves the block, and a top-level
// variable's when the program ends, after which the runtime checks (when
// FORS_CHECK_LEAKS is set) that nothing is left. Not covered: a jump out of
// the middle of an expression (`a ++ { break }`) leaks what was already
// worked out of it.
internal sealed class LlvmEmitter(string file, DiagnosticBag diagnostics)
{
  private enum Kind
  {
    Int,
    Bool,
    None,
    Text,

    // Code that never finishes (a break, a return), or a value already
    // reported as not supported.
    Never,
  }

  // Owned: the variable holds a reference of its own to its text, which is
  // released when it goes; a parameter only borrows its caller's.
  private sealed record Variable(string Pointer, Kind Kind, bool Owned = true);

  private sealed record Function(string Symbol, IReadOnlyList<Kind> Parameters, Kind Return);

  private readonly Dictionary<string, Function> _functions = [];

  // The latest binding of each top-level name; functions see the last one,
  // as the VM's do.
  private readonly Dictionary<string, Variable> _globals = [];

  // Every top-level variable holding text, released when the program ends.
  private readonly List<Variable> _ownedGlobals = [];

  private readonly StringBuilder _globalDefinitions = new();

  private readonly Dictionary<string, (string Name, int Length)> _strings = [];

  private readonly StringBuilder _stringDefinitions = new();

  private readonly Dictionary<string, string> _texts = [];

  // The function being written: its entry block's allocas, its other
  // instructions, the scopes of its locals and the loops it is in.
  private StringBuilder _allocas = new();
  private StringBuilder _body = new();
  private readonly List<Dictionary<string, Variable>> _scopes = [];

  // Beside each scope, the variables declared in it whose text to release
  // when it ends (a name bound twice in a scope is two variables).
  private readonly List<List<Variable>> _owned = [];

  // Each loop's targets, and how many scopes were open around it, so a
  // jump knows which to release.
  private readonly Stack<(string Continue, string Break, int Scopes)> _loops = new();
  private bool _inMain;
  private int _blockDepth;
  private Kind _returns;
  private bool _terminated;
  private string _label = "entry";
  private int _next;

  public string? Emit(ProgramNode program)
  {
    RejectDeclarations(program);
    foreach (var function in program.Functions)
    {
      RegisterFunction(function);
    }

    var main = EmitMain(program.Statements);
    var functions = new StringBuilder();
    foreach (var function in program.Functions)
    {
      functions.Append(EmitFunction(function));
    }

    if (diagnostics.Any())
    {
      return null;
    }

    var output = new StringBuilder();
    output.Append(Header);
    output.Append(_stringDefinitions);
    output.Append(_globalDefinitions);
    output.Append('\n');
    output.Append(functions);
    output.Append(main);
    return output.ToString();
  }

  private const string Header = """
    ; Written by fors build --experimental-llvm.

    declare void @fors_set_file(ptr, i64)
    declare void @fors_print_int(i64)
    declare void @fors_print_bool(i1 zeroext)
    declare void @fors_fail(ptr, i64, i64, i64) noreturn
    declare void @fors_print_text(ptr)
    declare ptr @fors_text_concat(ptr, ptr)
    declare ptr @fors_text_from_int(i64)
    declare ptr @fors_text_from_bool(i1 zeroext)
    declare zeroext i1 @fors_text_equal(ptr, ptr)
    declare i64 @fors_text_length(ptr)
    declare void @fors_text_retain(ptr)
    declare void @fors_text_release(ptr)
    declare void @fors_check_leaks()
    declare { i64, i1 } @llvm.sadd.with.overflow.i64(i64, i64)
    declare { i64, i1 } @llvm.ssub.with.overflow.i64(i64, i64)
    declare { i64, i1 } @llvm.smul.with.overflow.i64(i64, i64)


    """;

  private void RejectDeclarations(ProgramNode program)
  {
    foreach (var use in program.Uses)
    {
      Unsupported("modules", use.Span);
    }

    foreach (var declaration in program.Structs)
    {
      Unsupported("structs", declaration.Span);
    }

    foreach (var declaration in program.Enums)
    {
      Unsupported("enums", declaration.Span);
    }

    foreach (var declaration in program.Traits)
    {
      Unsupported("traits", declaration.Span);
    }

    foreach (var declaration in program.Impls)
    {
      Unsupported("traits", declaration.Span);
    }

    foreach (var declaration in program.TypeAliases)
    {
      Unsupported("type aliases", declaration.Span);
    }
  }

  private void RegisterFunction(FunctionDeclaration function)
  {
    if (function.TypeParameters.Count > 0)
    {
      Unsupported("generic functions", function.NameSpan);
    }

    var parameters = function.Parameters.Select(p => KindOf(p.Type)).ToList();
    var returns = function.ReturnType is null ? Kind.None : KindOf(function.ReturnType);
    _functions[function.Name] = new Function($"@fors.{function.Name}", parameters, returns);
  }

  private Kind KindOf(TypeNode type) => type switch
  {
    NamedType { Name: "int", Arguments: null or [] } => Kind.Int,
    NamedType { Name: "bool", Arguments: null or [] } => Kind.Bool,
    NamedType { Name: "none", Arguments: null or [] } => Kind.None,
    NamedType { Name: "string", Arguments: null or [] } => Kind.Text,
    _ => Unsupported("types other than int, bool, string and none", type.Span).Kind,
  };

  // The program's top-level code, as `main`: the file's name for errors
  // first, then the statements, then exit code 0.
  private string EmitMain(IReadOnlyList<Statement> statements)
  {
    StartFunction(inMain: true, Kind.None);
    var (name, length) = String(file);
    Emit($"call void @fors_set_file(ptr {name}, i64 {length})");
    foreach (var statement in statements)
    {
      EmitStatement(statement);
    }

    foreach (var global in _ownedGlobals)
    {
      ReleaseVariable(global);
    }

    Emit("call void @fors_check_leaks()");
    Terminate("ret i32 0");
    return $"define i32 @main() {{\nentry:\n{_allocas}{_body}}}\n";
  }

  private string EmitFunction(FunctionDeclaration declaration)
  {
    var function = _functions[declaration.Name];
    StartFunction(inMain: false, function.Return);
    var parameters = new List<string>();
    for (var i = 0; i < declaration.Parameters.Count; i++)
    {
      var parameter = declaration.Parameters[i];
      var kind = function.Parameters[i];
      var incoming = $"%p.{parameter.Name}";
      parameters.Add($"{Type(kind)} {incoming}");
      var slot = Local(parameter.Name, kind, owned: false);
      Emit($"store {Type(kind)} {incoming}, ptr {slot.Pointer}");
    }

    var (value, bodyKind) = EmitBlock(declaration.Body);
    if (!_terminated)
    {
      if (function.Return == Kind.None)
      {
        Discard(value, bodyKind);
        Terminate("ret void");
      }
      else if (bodyKind == function.Return)
      {
        Terminate($"ret {Type(function.Return)} {value}");
      }
      else
      {
        Unsupported("a function whose body ends without its value", declaration.Body.Span);
        Terminate("unreachable");
      }
    }

    return $"define internal {Type(function.Return)} {function.Symbol}({string.Join(", ", parameters)}) {{\n"
           + $"entry:\n{_allocas}{_body}}}\n\n";
  }

  private void StartFunction(bool inMain, Kind returns)
  {
    _allocas = new StringBuilder();
    _body = new StringBuilder();
    _scopes.Clear();
    _owned.Clear();
    PushScope();
    _loops.Clear();
    _inMain = inMain;
    _blockDepth = 0;
    _returns = returns;
    _terminated = false;
    _label = "entry";
  }

  // Statements

  private void EmitStatement(Statement statement)
  {
    switch (statement)
    {
      case ExpressionStatement { Expression: var expression } when Unparenthesized(expression) is ForExpression loop:
        EmitFor(loop);
        break;
      case ExpressionStatement s:
      {
        var (value, kind) = EmitExpression(s.Expression);
        Discard(value, kind);
        break;
      }
      case BindStatement s:
      {
        var (value, kind) = EmitExpression(s.Value);
        if (kind is Kind.None)
        {
          Unsupported("binding none", s.Value.Span);
          break;
        }

        if (kind is Kind.Never)
        {
          break;
        }

        // Top-level code outside any block binds globals; anything else,
        // locals.
        var variable = _inMain && _blockDepth == 0 ? Global(s.Name, kind) : Local(s.Name, kind);
        Emit($"store {Type(kind)} {value}, ptr {variable.Pointer}");
        break;
      }
      case AssignStatement { Fields: null } s:
      {
        var (value, kind) = EmitExpression(s.Value);
        if (kind is Kind.Never)
        {
          break;
        }

        if (Lookup(s.Name) is not { } variable || variable.Kind != kind)
        {
          Unsupported("this assignment", s.Span);
          break;
        }

        // the old text goes once the new one is in
        var old = "";
        if (kind is Kind.Text)
        {
          old = Temp();
          Emit($"{old} = load ptr, ptr {variable.Pointer}");
        }

        Emit($"store {Type(kind)} {value}, ptr {variable.Pointer}");
        if (kind is Kind.Text)
        {
          Release(old);
        }

        break;
      }
      case WhileStatement s:
        EmitWhile(s);
        break;
      case BreakStatement { Value: null }:
        if (_loops.TryPeek(out var breakLoop))
        {
          ReleaseScopesFrom(breakLoop.Scopes);
          Terminate($"br label %{breakLoop.Break}");
        }

        break;
      case ContinueStatement:
        if (_loops.TryPeek(out var continueLoop))
        {
          ReleaseScopesFrom(continueLoop.Scopes);
          Terminate($"br label %{continueLoop.Continue}");
        }

        break;
      case ReturnStatement s when !_inMain:
      {
        var (value, kind) = s.Value is null ? ("", Kind.None) : EmitExpression(s.Value);
        if (kind is Kind.Never)
        {
          break;
        }

        // A function returning none drops the value, as the VM's does.
        if (_returns == Kind.None)
        {
          Discard(value, kind);
        }

        ReleaseScopesFrom(0);
        Terminate(_returns == Kind.None ? "ret void" : $"ret {Type(_returns)} {value}");
        break;
      }
      default:
        Unsupported(Describe(statement), statement.Span);
        break;
    }
  }

  private void EmitWhile(WhileStatement loop)
  {
    var condition = NewLabel("while.condition");
    var body = NewLabel("while.body");
    var end = NewLabel("while.end");
    StartBlock(condition);
    var (test, kind) = EmitExpression(loop.Condition);
    if (kind != Kind.Bool)
    {
      return;
    }

    Terminate($"br i1 {test}, label %{body}, label %{end}");
    StartBlock(body);
    _loops.Push((condition, end, _scopes.Count));
    var (value, valueKind) = EmitBlock(loop.Body);
    Discard(value, valueKind);
    _loops.Pop();
    StartBlock(end, jumpTo: condition);
  }

  // `a..b >> for i { … }` as a statement: its list is thrown away, so none
  // is made. The bounds are worked out once; `..=` adds one to the end,
  // checked as the VM's range is.
  private void EmitFor(ForExpression loop)
  {
    if (Unparenthesized(loop.Iterable) is not RangeExpression range || loop.Pattern is not null)
    {
      Unsupported("a for over anything but a range", loop.Iterable.Span);
      return;
    }

    var (start, startKind) = EmitExpression(range.Start);
    var (end, endKind) = EmitExpression(range.End);
    if (startKind != Kind.Int || endKind != Kind.Int)
    {
      return;
    }

    if (range.Inclusive)
    {
      end = Checked("sadd", end, "1", range.Span);
    }

    var counter = Alloca(Kind.Int, "for.index");
    Emit($"store i64 {start}, ptr {counter}");
    var condition = NewLabel("for.condition");
    var body = NewLabel("for.body");
    var next = NewLabel("for.next");
    var done = NewLabel("for.end");
    StartBlock(condition);
    var index = Temp();
    Emit($"{index} = load i64, ptr {counter}");
    var more = Temp();
    Emit($"{more} = icmp slt i64 {index}, {end}");
    Terminate($"br i1 {more}, label %{body}, label %{done}");

    StartBlock(body);
    _loops.Push((next, done, _scopes.Count));
    PushScope();
    _blockDepth++;
    var variable = Local(loop.Variable, Kind.Int);
    Emit($"store i64 {index}, ptr {variable.Pointer}");
    var (value, valueKind) = EmitBlock(loop.Body);
    Discard(value, valueKind);
    _blockDepth--;
    PopScope();
    _loops.Pop();

    StartBlock(next);
    var current = Temp();
    Emit($"{current} = load i64, ptr {counter}");
    var following = Temp();
    Emit($"{following} = add nsw i64 {current}, 1");
    Emit($"store i64 {following}, ptr {counter}");
    StartBlock(done, jumpTo: condition);
  }

  // Expressions

  private (string Value, Kind Kind) EmitExpression(Expression expression)
  {
    switch (expression)
    {
      case IntLiteralExpression e:
        return (e.Value.ToString(CultureInfo.InvariantCulture), Kind.Int);
      case BoolLiteralExpression e:
        return (e.Value ? "true" : "false", Kind.Bool);
      case StringLiteralExpression e:
        return (Text(e.Value), Kind.Text);
      case InterpolatedStringExpression e:
        return EmitInterpolation(e);
      case ParenthesizedExpression e:
        return EmitExpression(e.Inner);
      case NameExpression e when Lookup(e.Name) is { } variable:
      {
        var value = Temp();
        Emit($"{value} = load {Type(variable.Kind)}, ptr {variable.Pointer}");
        if (variable.Kind is Kind.Text)
        {
          Retain(value);
        }

        return (value, variable.Kind);
      }
      case UnaryExpression e:
        return EmitUnary(e);
      case BinaryExpression { Operator: BinaryOperator.And or BinaryOperator.Or } e:
        return EmitAndOr(e);
      case BinaryExpression e:
        return EmitBinary(e);
      case CallExpression e:
        return EmitCall(e);
      case IfExpression { Bind: null } e:
        return EmitIf(e);
      case BlockExpression e:
        return EmitBlock(e);
      default:
        return Unsupported(Describe(expression), expression.Span);
    }
  }

  private (string Value, Kind Kind) EmitBlock(BlockExpression block)
  {
    PushScope();
    _blockDepth++;
    var result = ("", Kind.None);
    for (var i = 0; i < block.Statements.Count; i++)
    {
      var statement = block.Statements[i];
      if (i == block.Statements.Count - 1 && statement is ExpressionStatement last
                                          && Unparenthesized(last.Expression) is not ForExpression)
      {
        result = EmitExpression(last.Expression);
      }
      else
      {
        EmitStatement(statement);
      }
    }

    // the block's value is worked out before its variables go
    _blockDepth--;
    PopScope();
    return _terminated ? ("", Kind.Never) : result;
  }

  private (string Value, Kind Kind) EmitUnary(UnaryExpression e)
  {
    var (operand, kind) = EmitExpression(e.Operand);
    switch (e.Operator, kind)
    {
      case (UnaryOperator.Negate, Kind.Int):
        return (Checked("ssub", "0", operand, e.Span), Kind.Int);
      case (UnaryOperator.Not, Kind.Bool):
      {
        var value = Temp();
        Emit($"{value} = xor i1 {operand}, true");
        return (value, Kind.Bool);
      }
      case (_, Kind.Never):
        return ("", Kind.Never);
      default:
        return Unsupported("this operator", e.Span);
    }
  }

  private (string Value, Kind Kind) EmitBinary(BinaryExpression e)
  {
    var (left, leftKind) = EmitExpression(e.Left);
    var (right, rightKind) = EmitExpression(e.Right);
    if (leftKind is Kind.Never || rightKind is Kind.Never)
    {
      return ("", Kind.Never);
    }

    if (leftKind != rightKind || leftKind is Kind.None)
    {
      return Unsupported("this operator on these values", e.Span);
    }

    if (leftKind is Kind.Text)
    {
      return EmitTextOperator(e, left, right);
    }

    switch (e.Operator)
    {
      case BinaryOperator.Add when leftKind is Kind.Int:
        return (Checked("sadd", left, right, e.Span), Kind.Int);
      case BinaryOperator.Subtract when leftKind is Kind.Int:
        return (Checked("ssub", left, right, e.Span), Kind.Int);
      case BinaryOperator.Multiply when leftKind is Kind.Int:
        return (Checked("smul", left, right, e.Span), Kind.Int);
      case BinaryOperator.Divide or BinaryOperator.Remainder when leftKind is Kind.Int:
        return (Divide(e.Operator == BinaryOperator.Divide ? "sdiv" : "srem", left, right, e.Span), Kind.Int);
      case BinaryOperator.Equal or BinaryOperator.NotEqual or BinaryOperator.Less or BinaryOperator.Greater
        or BinaryOperator.LessEqual or BinaryOperator.GreaterEqual:
      {
        // Ints by sign; bools as 0 and 1, so false comes first.
        var signed = leftKind is Kind.Int;
        var condition = e.Operator switch
        {
          BinaryOperator.Equal => "eq",
          BinaryOperator.NotEqual => "ne",
          BinaryOperator.Less => signed ? "slt" : "ult",
          BinaryOperator.Greater => signed ? "sgt" : "ugt",
          BinaryOperator.LessEqual => signed ? "sle" : "ule",
          _ => signed ? "sge" : "uge",
        };
        var value = Temp();
        Emit($"{value} = icmp {condition} {Type(leftKind)} {left}, {right}");
        return (value, Kind.Bool);
      }
      default:
        return Unsupported("this operator", e.Span);
    }
  }

  // `++` and `==`, `!=` on text; text isn't ordered here yet.
  private (string Value, Kind Kind) EmitTextOperator(BinaryExpression e, string left, string right)
  {
    switch (e.Operator)
    {
      case BinaryOperator.Concat:
      {
        var joined = Concat(left, right);
        Release(left);
        Release(right);
        return (joined, Kind.Text);
      }
      case BinaryOperator.Equal or BinaryOperator.NotEqual:
      {
        var equal = Temp();
        Emit($"{equal} = call zeroext i1 @fors_text_equal(ptr {left}, ptr {right})");
        Release(left);
        Release(right);
        if (e.Operator == BinaryOperator.Equal)
        {
          return (equal, Kind.Bool);
        }

        var value = Temp();
        Emit($"{value} = xor i1 {equal}, true");
        return (value, Kind.Bool);
      }
      default:
        return Unsupported("this operator on text", e.Span);
    }
  }

  // Each part as text, joined from the left with `++`.
  private (string Value, Kind Kind) EmitInterpolation(InterpolatedStringExpression e)
  {
    string? joined = null;
    foreach (var part in e.Parts)
    {
      var (value, kind) = EmitExpression(part);
      if (kind is Kind.Never)
      {
        return ("", Kind.Never);
      }

      if (AsText(value, kind) is not { } text)
      {
        return Unsupported("this value in text", part.Span);
      }

      if (joined is null)
      {
        joined = text;
        continue;
      }

      var longer = Concat(joined, text);
      Release(joined);
      Release(text);
      joined = longer;
    }

    return (joined ?? Text(""), Kind.Text);
  }

  // A value as `string` shows it: text as it is, ints and bools through the
  // runtime; null for any other kind.
  private string? AsText(string value, Kind kind)
  {
    switch (kind)
    {
      case Kind.Text:
        return value;
      case Kind.Int:
      {
        var text = Temp();
        Emit($"{text} = call ptr @fors_text_from_int(i64 {value})");
        return text;
      }
      case Kind.Bool:
      {
        var text = Temp();
        Emit($"{text} = call ptr @fors_text_from_bool(i1 zeroext {value})");
        return text;
      }
      default:
        return null;
    }
  }

  private string Concat(string left, string right)
  {
    var value = Temp();
    Emit($"{value} = call ptr @fors_text_concat(ptr {left}, ptr {right})");
    return value;
  }

  // The right side runs only when it decides the answer.
  private (string Value, Kind Kind) EmitAndOr(BinaryExpression e)
  {
    var isAnd = e.Operator == BinaryOperator.And;
    var (left, leftKind) = EmitExpression(e.Left);
    if (leftKind != Kind.Bool)
    {
      return leftKind is Kind.Never ? ("", Kind.Never) : Unsupported("this operator", e.Span);
    }

    var leftEnd = _label;
    var rightStart = NewLabel(isAnd ? "and.right" : "or.right");
    var end = NewLabel(isAnd ? "and.end" : "or.end");
    Terminate(isAnd
      ? $"br i1 {left}, label %{rightStart}, label %{end}"
      : $"br i1 {left}, label %{end}, label %{rightStart}");
    StartBlock(rightStart);
    var (right, rightKind) = EmitExpression(e.Right);
    var rightEnd = _label;
    var rightLive = !_terminated && rightKind == Kind.Bool;
    StartBlock(end);
    var shortCut = isAnd ? "false" : "true";
    if (!rightLive)
    {
      return (shortCut, Kind.Bool);
    }

    var value = Temp();
    Emit($"{value} = phi i1 [ {shortCut}, %{leftEnd} ], [ {right}, %{rightEnd} ]");
    return (value, Kind.Bool);
  }

  private (string Value, Kind Kind) EmitIf(IfExpression e)
  {
    var (condition, kind) = EmitExpression(e.Condition);
    if (kind != Kind.Bool)
    {
      return ("", Kind.Never);
    }

    var then = NewLabel("if.then");
    var otherwise = NewLabel("if.else");
    var end = NewLabel("if.end");
    Terminate($"br i1 {condition}, label %{then}, label %{otherwise}");

    StartBlock(then);
    var (thenValue, thenKind) = EmitBlock(e.Then);
    if (e.Else is null)
    {
      // an if without an else gives no value here, so its text goes
      Discard(thenValue, thenKind);
    }

    var thenEnd = _label;
    var thenLive = !_terminated;
    StartBlock(otherwise, jumpTo: end);

    var (elseValue, elseKind) = e.Else is null ? ("", Kind.None) : EmitExpression(e.Else);
    var elseEnd = _label;
    var elseLive = !_terminated;
    StartBlock(end);

    switch (thenLive, elseLive)
    {
      case (false, false):
        Terminate("unreachable");
        return ("", Kind.Never);
      case (true, false):
        return (thenValue, thenKind);
      case (false, true):
        return (elseValue, elseKind);
    }

    // An if without an else, or with branches of different kinds, gives no
    // value here (the VM's would be optional).
    if (e.Else is null || thenKind != elseKind || thenKind is Kind.None)
    {
      return ("", Kind.None);
    }

    var value = Temp();
    Emit($"{value} = phi {Type(thenKind)} [ {thenValue}, %{thenEnd} ], [ {elseValue}, %{elseEnd} ]");
    return (value, thenKind);
  }

  private (string Value, Kind Kind) EmitCall(CallExpression e)
  {
    if (e.Callee is not NameExpression { Name: var name } || Lookup(name) is not null)
    {
      return Unsupported("calling this", e.Callee.Span);
    }

    var arguments = new List<(string Value, Kind Kind)>();
    foreach (var argument in e.Arguments)
    {
      var emitted = EmitExpression(argument);
      if (emitted.Kind is Kind.Never)
      {
        return ("", Kind.Never);
      }

      arguments.Add(emitted);
    }

    if (_functions.TryGetValue(name, out var function))
    {
      if (arguments.Count != function.Parameters.Count
          || arguments.Where((a, i) => a.Kind != function.Parameters[i]).Any())
      {
        return Unsupported("this call", e.Span);
      }

      var list = string.Join(", ", arguments.Select(a => $"{Type(a.Kind)} {a.Value}"));
      var value = "";
      if (function.Return == Kind.None)
      {
        Emit($"call void {function.Symbol}({list})");
      }
      else
      {
        value = Temp();
        Emit($"{value} = call {Type(function.Return)} {function.Symbol}({list})");
      }

      // the function borrowed them
      foreach (var argument in arguments)
      {
        Discard(argument.Value, argument.Kind);
      }

      return (value, function.Return);
    }

    switch (name, arguments)
    {
      case ("print", [var printed]):
        switch (printed.Kind)
        {
          case Kind.Int:
            Emit($"call void @fors_print_int(i64 {printed.Value})");
            return ("", Kind.None);
          case Kind.Bool:
            Emit($"call void @fors_print_bool(i1 zeroext {printed.Value})");
            return ("", Kind.None);
          case Kind.Text:
            Emit($"call void @fors_print_text(ptr {printed.Value})");
            Release(printed.Value);
            return ("", Kind.None);
        }

        break;
      case ("string", [var shown]) when AsText(shown.Value, shown.Kind) is { } text:
        return (text, Kind.Text);
      case ("length", [{ Kind: Kind.Text } measured]):
      {
        var value = Temp();
        Emit($"{value} = call i64 @fors_text_length(ptr {measured.Value})");
        Release(measured.Value);
        return (value, Kind.Int);
      }
    }

    return Unsupported($"'{name}' here", e.Callee.Span);
  }

  // Checked arithmetic: LLVM's overflow intrinsics, failing as the VM does.
  private string Checked(string operation, string left, string right, Span span)
  {
    var pair = Temp();
    Emit($"{pair} = call {{ i64, i1 }} @llvm.{operation}.with.overflow.i64(i64 {left}, i64 {right})");
    var value = Temp();
    Emit($"{value} = extractvalue {{ i64, i1 }} {pair}, 0");
    var overflowed = Temp();
    Emit($"{overflowed} = extractvalue {{ i64, i1 }} {pair}, 1");
    FailIf(overflowed, "integer overflow", span);
    return value;
  }

  // Division and remainder: by zero, and the smallest int by -1, are the
  // VM's errors.
  private string Divide(string operation, string left, string right, Span span)
  {
    var byZero = Temp();
    Emit($"{byZero} = icmp eq i64 {right}, 0");
    FailIf(byZero, "division by zero", span);
    var smallest = Temp();
    Emit($"{smallest} = icmp eq i64 {left}, {long.MinValue.ToString(CultureInfo.InvariantCulture)}");
    var minusOne = Temp();
    Emit($"{minusOne} = icmp eq i64 {right}, -1");
    var both = Temp();
    Emit($"{both} = and i1 {smallest}, {minusOne}");
    FailIf(both, "integer overflow", span);
    var value = Temp();
    Emit($"{value} = {operation} i64 {left}, {right}");
    return value;
  }

  private void FailIf(string condition, string message, Span span)
  {
    var fail = NewLabel("fail");
    var ok = NewLabel("ok");
    Terminate($"br i1 {condition}, label %{fail}, label %{ok}");
    StartBlock(fail);
    var (name, length) = String(message);
    Emit($"call void @fors_fail(ptr {name}, i64 {length}, i64 {span.Start.Line}, i64 {span.Start.Column})");
    Terminate("unreachable");
    StartBlock(ok);
  }

  // Reference counting

  private void Retain(string text)
  {
    if (!IsLiteral(text))
    {
      Emit($"call void @fors_text_retain(ptr {text})");
    }
  }

  private void Release(string text)
  {
    if (!IsLiteral(text))
    {
      Emit($"call void @fors_text_release(ptr {text})");
    }
  }

  // A literal's count is -1, so retaining or releasing it does nothing.
  private static bool IsLiteral(string text) => text.StartsWith("@text.", StringComparison.Ordinal);

  // A value nothing takes: its text, if it is one, goes.
  private void Discard(string value, Kind kind)
  {
    if (kind is Kind.Text)
    {
      Release(value);
    }
  }

  private void ReleaseVariable(Variable variable)
  {
    var text = Temp();
    Emit($"{text} = load ptr, ptr {variable.Pointer}");
    Release(text);
  }

  private void PushScope()
  {
    _scopes.Add([]);
    _owned.Add([]);
  }

  // Ends the innermost scope, releasing its variables' texts (unless the
  // code here never runs, after a jump that released them).
  private void PopScope()
  {
    if (!_terminated)
    {
      ReleaseScope(_owned[^1]);
    }

    _scopes.RemoveAt(_scopes.Count - 1);
    _owned.RemoveAt(_owned.Count - 1);
  }

  // Before a jump out of scopes: releases the texts of every scope from
  // `first` on, innermost first, leaving the scopes open for the code after.
  private void ReleaseScopesFrom(int first)
  {
    for (var i = _owned.Count - 1; i >= first; i--)
    {
      ReleaseScope(_owned[i]);
    }
  }

  private void ReleaseScope(List<Variable> variables)
  {
    for (var i = variables.Count - 1; i >= 0; i--)
    {
      ReleaseVariable(variables[i]);
    }
  }

  // Names

  private Variable? Lookup(string name)
  {
    for (var i = _scopes.Count - 1; i >= 0; i--)
    {
      if (_scopes[i].TryGetValue(name, out var variable))
      {
        return variable;
      }
    }

    return _globals.GetValueOrDefault(name);
  }

  // A new global for a top-level bind; binding the name again makes another.
  private Variable Global(string name, Kind kind)
  {
    var pointer = $"@g.{name}.{_next++}";
    var zero = kind switch
    {
      Kind.Bool => "false",
      Kind.Text => "null",
      _ => "0",
    };
    _globalDefinitions.Append($"{pointer} = internal global {Type(kind)} {zero}\n");
    var variable = new Variable(pointer, kind);
    _globals[name] = variable;
    if (kind is Kind.Text)
    {
      _ownedGlobals.Add(variable);
    }

    return variable;
  }

  private Variable Local(string name, Kind kind, bool owned = true)
  {
    var variable = new Variable(Alloca(kind, name), kind, owned);
    _scopes[^1][name] = variable;
    if (kind is Kind.Text && owned)
    {
      _owned[^1].Add(variable);
    }

    return variable;
  }

  private string Alloca(Kind kind, string name)
  {
    var pointer = $"%v.{name}.{_next++}";
    _allocas.Append($"  {pointer} = alloca {Type(kind)}\n");
    return pointer;
  }

  // Bytes for the runtime to read (a file's name, an error's message), as a
  // constant of their UTF-8 bytes; each one once.
  private (string Name, int Length) String(string text)
  {
    if (_strings.TryGetValue(text, out var known))
    {
      return known;
    }

    var (bytes, length) = Bytes(text);
    var name = $"@s.{_strings.Count}";
    _stringDefinitions.Append($"{name} = private unnamed_addr constant [{length} x i8] {bytes}\n");
    _strings[text] = (name, length);
    return (name, length);
  }

  // A text literal: a constant with the header of any text, its count -1
  // so it is never changed or freed; each one once.
  private string Text(string text)
  {
    if (_texts.TryGetValue(text, out var known))
    {
      return known;
    }

    var (bytes, length) = Bytes(text);
    var name = $"@text.{_texts.Count}";
    _stringDefinitions.Append($"{name} = private unnamed_addr constant {{ i64, i64, [{length} x i8] }} "
                              + $"{{ i64 -1, i64 {length}, [{length} x i8] {bytes} }}, align 8\n");
    _texts[text] = name;
    return name;
  }

  // Text's UTF-8 bytes as an LLVM constant, `c"…"` with anything but plain
  // printable ASCII written as \XX.
  private static (string Constant, int Length) Bytes(string text)
  {
    var bytes = Encoding.UTF8.GetBytes(text);
    var escaped = new StringBuilder();
    foreach (var b in bytes)
    {
      if (b is >= 0x20 and < 0x7f and not (byte)'"' and not (byte)'\\')
      {
        escaped.Append((char)b);
      }
      else
      {
        escaped.Append('\\').Append(b.ToString("X2", CultureInfo.InvariantCulture));
      }
    }

    return ($"c\"{escaped}\"", bytes.Length);
  }

  // Writing instructions

  private void Emit(string instruction)
  {
    if (_terminated)
    {
      // code after a jump never runs, but must be in a block of its own
      _label = NewLabel("dead");
      _body.Append($"{_label}:\n");
      _terminated = false;
    }

    _body.Append("  ").Append(instruction).Append('\n');
  }

  private void Terminate(string instruction)
  {
    Emit(instruction);
    _terminated = true;
  }

  // Starts a block. The block before, unless it already ended, goes on to
  // jumpTo, or straight into this one (a loop's body jumps back to its
  // condition, an if's branch to its end).
  private void StartBlock(string label, string? jumpTo = null)
  {
    if (!_terminated)
    {
      Terminate($"br label %{jumpTo ?? label}");
    }

    _body.Append($"{label}:\n");
    _label = label;
    _terminated = false;
  }

  private string Temp() => $"%t{_next++}";

  private string NewLabel(string hint) => $"{hint}.{_next++}";

  private static string Type(Kind kind) => kind switch
  {
    Kind.Int => "i64",
    Kind.Bool => "i1",
    Kind.Text => "ptr",
    _ => "void",
  };

  private static Expression Unparenthesized(Expression expression) =>
    expression is ParenthesizedExpression p ? Unparenthesized(p.Inner) : expression;

  private (string Value, Kind Kind) Unsupported(string what, Span span)
  {
    diagnostics.Report($"--experimental-llvm doesn't support {what} yet", span);
    return ("", Kind.Never);
  }

  private static string Describe(object node) => node switch
  {
    FloatLiteralExpression => "floats",
    NoneLiteralExpression => "none",
    ListLiteralExpression => "lists",
    MapLiteralExpression => "maps",
    TupleExpression => "tuples",
    LambdaExpression => "lambdas",
    FieldExpression => "fields",
    MatchExpression => "match",
    RangeExpression => "ranges outside a for",
    ForExpression => "a for whose list is used",
    IfExpression => "a binding if",
    LocalFunctionStatement => "local functions",
    BreakStatement => "break with a value",
    ReturnStatement => "return at the top level",
    _ => node.GetType().Name.Replace("Expression", "").Replace("Statement", "").ToLowerInvariant(),
  };
}
