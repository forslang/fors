using System.Globalization;
using System.Text;
using Fors.Checking;
using Fors.Syntax;

namespace Fors.Llvm;

// The LLVM experiment: a checked program written as textual LLVM IR, which
// clang compiles and links with the Rust runtime (runtime/). It covers ints,
// bools, arithmetic (checked for overflow, as the VM's), comparisons, locals
// and top-level variables, if, while, `for` over a range or a list as a
// statement, functions and print; text: literals, `++`, interpolation,
// `string`, `==`, `length` and printing it; and lists of any of these:
// literals, `++`, `push`, `length`, `get(i) ?? fallback`, `==`, `for`,
// printing them and `string`. Anything else is reported as not supported
// yet. The VM stays the reference: a program must print exactly what the VM
// prints, and fail with the same errors.
//
// Each local is an alloca in its function's entry block, which LLVM's
// mem2reg turns into registers; top-level variables are globals, which
// functions read and write as the VM's do; a value is an LLVM operand (a
// register or a constant) and its kind.
//
// Text is a pointer to one block: a header of two i64s, its reference count
// and its length in bytes, then its UTF-8 bytes. A literal is a constant of
// that shape whose count is -1, never changed or freed; the runtime makes
// any other text. A list is a pointer to one block too (`%list`): its
// count, its length and the kind of its items (a tag, see `Tag`), then the
// items, 8 bytes each: an int as it is, a bool as 0 or 1, a text or a list
// as its pointer. The runtime's functions borrow their arguments, and what a
// list holds it holds a reference to.
//
// Texts and lists are reference counted. An expression of one gives a
// reference of its own: a new one from the runtime has the count 1, reading
// a variable or an item retains, and a text literal needs nothing, since
// retaining and releasing it do nothing. Whatever takes the value gives that
// reference up: a bind hands it to the variable, `=>` releases the
// variable's old value, an item put in a new list is the list's, operators,
// `length`, `print`, `push` and calls release their arguments after using
// them (a function only borrows its parameters), and a value thrown away is
// released. A variable's value is released when its block ends, or when a
// `break`, `continue` or `return` leaves the block, and a top-level
// variable's when the program ends, after which the runtime checks (when
// FORS_CHECK_LEAKS is set) that nothing is left. Not covered: a jump out of
// the middle of an expression (`a ++ { break }`) leaks what was already
// worked out of it.
//
// It is becoming a real backend (see "The native backend" in CLAUDE.md):
// the checker's type for every expression is given (types), and decides an
// expression's kind wherever the emitter handles that type (EmitExpression);
// the emitter's own reckoning (Joined, Fits, Kind.Unknown) is left for what
// the checker can't tell either, such as a list nothing ever says the items
// of.
internal sealed class LlvmEmitter(
  string file,
  IReadOnlyDictionary<Expression, TypeSymbol> types,
  DiagnosticBag diagnostics)
{
  private enum Shape
  {
    Int,
    Bool,
    None,
    Text,
    List,

    // The items of `[]`, which nothing says the kind of.
    Unknown,

    // Code that never finishes (a break, a return), or a value already
    // reported as not supported.
    Never,
  }

  // A value's kind; a list's says what its items are. Equal by shape and
  // item, so `[[int]]` is one kind wherever it is made.
  private sealed record Kind(Shape Shape, Kind? Item = null)
  {
    public static readonly Kind Int = new(Shape.Int);
    public static readonly Kind Bool = new(Shape.Bool);
    public static readonly Kind None = new(Shape.None);
    public static readonly Kind Text = new(Shape.Text);
    public static readonly Kind Unknown = new(Shape.Unknown);
    public static readonly Kind Never = new(Shape.Never);

    public static Kind ListOf(Kind item) => new(Shape.List, item);

    public bool IsList => Shape == Shape.List;

    // Held by reference count: text and lists.
    public bool IsCounted => Shape is Shape.Text or Shape.List;
  }

  // Owned: the variable holds a reference of its own to its value, which is
  // released when it goes; a parameter only borrows its caller's.
  private sealed record Variable(string Pointer, Kind Kind, bool Owned = true);

  private sealed record Function(string Symbol, IReadOnlyList<Kind> Parameters, Kind Return);

  private readonly Dictionary<string, Function> _functions = [];

  // The latest binding of each top-level name; functions see the last one,
  // as the VM's do.
  private readonly Dictionary<string, Variable> _globals = [];

  // Every top-level variable holding text or a list, released when the
  // program ends.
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

  // Beside each scope, the variables declared in it whose value to release
  // when it ends (a name bound twice in a scope is two variables).
  private readonly List<List<Variable>> _owned = [];

  // Each loop's targets, and how many scopes were open around it, so a
  // jump knows which to release.
  private readonly Stack<(string Continue, string Break, int Scopes)> _loops = new();
  private bool _inMain;
  private int _blockDepth;
  private Kind _returns = Kind.None;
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

    %list = type { i64, i64, i64, [0 x i64] }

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
    declare ptr @fors_list_new(i64, i64)
    declare void @fors_list_retain(ptr)
    declare void @fors_list_release(ptr)
    declare ptr @fors_list_concat(ptr, ptr, i64)
    declare ptr @fors_list_push_value(ptr, i64, i64)
    declare ptr @fors_list_push_pointer(ptr, ptr, i64)
    declare zeroext i1 @fors_list_equal(ptr, ptr)
    declare ptr @fors_text_from_list(ptr)
    declare void @fors_print_list(ptr)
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

  private Kind KindOf(TypeNode type)
  {
    switch (type)
    {
      case NamedType { Name: "int", Arguments: null or [] }:
        return Kind.Int;
      case NamedType { Name: "bool", Arguments: null or [] }:
        return Kind.Bool;
      case NamedType { Name: "none", Arguments: null or [] }:
        return Kind.None;
      case NamedType { Name: "string", Arguments: null or [] }:
        return Kind.Text;
      case ListType list:
      {
        var item = KindOf(list.Element);
        return item == Kind.Never ? Kind.Never : Kind.ListOf(item);
      }
      default:
        return Unsupported("types other than int, bool, string, none and lists of them", type.Span).Kind;
    }
  }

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
      else if (Fits(function.Return, bodyKind))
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
        EmitBind(s);
        break;
      case AssignStatement { Fields: null } s:
      {
        var (value, kind) = EmitExpression(s.Value);
        if (kind == Kind.Never)
        {
          break;
        }

        if (Lookup(s.Name) is not { } variable || !Fits(variable.Kind, kind))
        {
          Unsupported("this assignment", s.Span);
          break;
        }

        // the old value goes once the new one is in
        var old = "";
        if (kind.IsCounted)
        {
          old = Temp();
          Emit($"{old} = load ptr, ptr {variable.Pointer}");
        }

        Emit($"store {Type(variable.Kind)} {value}, ptr {variable.Pointer}");
        if (kind.IsCounted)
        {
          Release(old, variable.Kind);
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
        if (kind == Kind.Never)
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

  // A bind's variable has the kind written after its name, if any, or its
  // value's; an empty list needs it written, since its items have no kind.
  private void EmitBind(BindStatement s)
  {
    var declared = s.Type is null ? null : KindOf(s.Type);
    var (value, kind) = EmitExpression(s.Value);
    if (kind == Kind.Never || declared == Kind.Never)
    {
      return;
    }

    if (kind == Kind.None)
    {
      Unsupported("binding none", s.Value.Span);
      return;
    }

    var variableKind = declared ?? kind;
    if (!Fits(variableKind, kind))
    {
      Unsupported("this value for its type", s.Value.Span);
      return;
    }

    if (HasUnknown(variableKind))
    {
      Unsupported($"a list whose items nothing tells the type of (write '-> {s.Name}: [int]')", s.Value.Span);
      return;
    }

    // Top-level code outside any block binds globals; anything else, locals.
    var variable = _inMain && _blockDepth == 0 ? Global(s.Name, variableKind) : Local(s.Name, variableKind);
    Emit($"store {Type(variableKind)} {value}, ptr {variable.Pointer}");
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

  // A `for` as a statement: the list it would make is thrown away, so none
  // is made.
  private void EmitFor(ForExpression loop)
  {
    if (loop.Pattern is not null)
    {
      Unsupported("a for taking items apart", loop.VariableSpan);
      return;
    }

    if (Unparenthesized(loop.Iterable) is RangeExpression range)
    {
      EmitForRange(loop, range);
    }
    else
    {
      EmitForList(loop);
    }
  }

  // `a..b >> for i { … }`: the bounds are worked out once; `..=` adds one to
  // the end, checked as the VM's range is.
  private void EmitForRange(ForExpression loop, RangeExpression range)
  {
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

    EmitCountedLoop(loop, start, end, index => (index, Kind.Int));
  }

  // `xs >> for x { … }`: the list is held for the whole loop, as a hidden
  // variable in a scope of its own (so a `return` inside releases it, and a
  // `break` leaves it for the loop's end), and each round takes an item.
  private void EmitForList(ForExpression loop)
  {
    PushScope();
    var (list, kind) = EmitExpression(loop.Iterable);
    if (kind == Kind.Never)
    {
      PopScope();
      return;
    }

    if (!kind.IsList || HasUnknown(kind.Item!))
    {
      Discard(list, kind);
      Unsupported("a for over anything but a range or a list", loop.Iterable.Span);
      PopScope();
      return;
    }

    var held = Local("for.list", kind);
    Emit($"store ptr {list}, ptr {held.Pointer}");
    var length = LengthOf(list);
    EmitCountedLoop(loop, "0", length, index => (LoadItem(ItemAddress(list, index), kind.Item!), kind.Item!));
    PopScope();
  }

  // A loop counting from start up to end (not included); each round binds
  // the loop's variable to what item gives for the index.
  private void EmitCountedLoop(ForExpression loop, string start, string end, Func<string, (string, Kind)> item)
  {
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
    var (value, kind) = item(index);
    var variable = Local(loop.Variable, kind);
    Emit($"store {Type(kind)} {value}, ptr {variable.Pointer}");
    var (bodyValue, bodyKind) = EmitBlock(loop.Body);
    Discard(bodyValue, bodyKind);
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

  // An expression's value and kind. The kind is the checker's type for it
  // wherever the emitter makes the same sort of value of it (both say a
  // list, and the checker knows its items, which the emitter can't tell for
  // an empty list), and what the emitter worked out where the checker's
  // type is one it doesn't handle yet, or still holds an unknown.
  private (string Value, Kind Kind) EmitExpression(Expression expression)
  {
    var (value, kind) = EmitUntyped(expression);
    if (kind != Kind.Never && types.TryGetValue(expression, out var type) && KindOf(type) is { } fromChecker
        && fromChecker.Shape == kind.Shape && !HasUnknown(fromChecker))
    {
      kind = fromChecker;
    }

    return (value, kind);
  }

  private (string Value, Kind Kind) EmitUntyped(Expression expression)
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
      case ListLiteralExpression e:
        return EmitList(e);
      case ParenthesizedExpression e:
        return EmitExpression(e.Inner);
      case NameExpression e when Lookup(e.Name) is { } variable:
      {
        var value = Temp();
        Emit($"{value} = load {Type(variable.Kind)}, ptr {variable.Pointer}");
        Retain(value, variable.Kind);
        return (value, variable.Kind);
      }
      case UnaryExpression e:
        return EmitUnary(e);
      case BinaryExpression { Operator: BinaryOperator.And or BinaryOperator.Or } e:
        return EmitAndOr(e);
      case BinaryExpression { Operator: BinaryOperator.Fallback } e
        when Unparenthesized(e.Left) is CallExpression
             {
               Callee: NameExpression { Name: "get" }, Arguments: [var list, var index],
             }
             && IsBuiltin("get"):
        return EmitGetOr(list, index, e.Right, e.Span);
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
    if (kind == Kind.Never)
    {
      return ("", Kind.Never);
    }

    if (e.Operator == UnaryOperator.Negate && kind == Kind.Int)
    {
      return (Checked("ssub", "0", operand, e.Span), Kind.Int);
    }

    if (e.Operator == UnaryOperator.Not && kind == Kind.Bool)
    {
      var value = Temp();
      Emit($"{value} = xor i1 {operand}, true");
      return (value, Kind.Bool);
    }

    return Unsupported("this operator", e.Span);
  }

  private (string Value, Kind Kind) EmitBinary(BinaryExpression e)
  {
    var (left, leftKind) = EmitExpression(e.Left);
    var (right, rightKind) = EmitExpression(e.Right);
    if (leftKind == Kind.Never || rightKind == Kind.Never)
    {
      return ("", Kind.Never);
    }

    if (leftKind.IsList && rightKind.IsList)
    {
      return EmitListOperator(e, left, right, Joined(leftKind, rightKind));
    }

    if (leftKind != rightKind || leftKind == Kind.None)
    {
      return Unsupported("this operator on these values", e.Span);
    }

    if (leftKind == Kind.Text)
    {
      return EmitTextOperator(e, left, right);
    }

    switch (e.Operator)
    {
      case BinaryOperator.Add when leftKind == Kind.Int:
        return (Checked("sadd", left, right, e.Span), Kind.Int);
      case BinaryOperator.Subtract when leftKind == Kind.Int:
        return (Checked("ssub", left, right, e.Span), Kind.Int);
      case BinaryOperator.Multiply when leftKind == Kind.Int:
        return (Checked("smul", left, right, e.Span), Kind.Int);
      case BinaryOperator.Divide or BinaryOperator.Remainder when leftKind == Kind.Int:
        return (Divide(e.Operator == BinaryOperator.Divide ? "sdiv" : "srem", left, right, e.Span), Kind.Int);
      case BinaryOperator.Equal or BinaryOperator.NotEqual or BinaryOperator.Less or BinaryOperator.Greater
        or BinaryOperator.LessEqual or BinaryOperator.GreaterEqual:
      {
        // Ints by sign; bools as 0 and 1, so false comes first.
        var signed = leftKind == Kind.Int;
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
        Release(left, Kind.Text);
        Release(right, Kind.Text);
        return (joined, Kind.Text);
      }
      case BinaryOperator.Equal or BinaryOperator.NotEqual:
        return Equality(e, "@fors_text_equal", left, right, Kind.Text);
      default:
        return Unsupported("this operator on text", e.Span);
    }
  }

  // `++` and `==`, `!=` on lists of one kind; lists aren't ordered here yet.
  private (string Value, Kind Kind) EmitListOperator(BinaryExpression e, string left, string right, Kind? kind)
  {
    if (kind is null)
    {
      return Unsupported("this operator on lists of different kinds", e.Span);
    }

    switch (e.Operator)
    {
      case BinaryOperator.Concat:
      {
        var joined = Temp();
        Emit($"{joined} = call ptr @fors_list_concat(ptr {left}, ptr {right}, i64 {Tag(kind.Item!)})");
        Release(left, kind);
        Release(right, kind);
        return (joined, kind);
      }
      case BinaryOperator.Equal or BinaryOperator.NotEqual:
        return Equality(e, "@fors_list_equal", left, right, kind);
      default:
        return Unsupported("this operator on lists", e.Span);
    }
  }

  // `==` or `!=` through the runtime's comparison, the two released after.
  private (string Value, Kind Kind) Equality(BinaryExpression e, string compare, string left, string right, Kind kind)
  {
    var equal = Temp();
    Emit($"{equal} = call zeroext i1 {compare}(ptr {left}, ptr {right})");
    Release(left, kind);
    Release(right, kind);
    if (e.Operator == BinaryOperator.Equal)
    {
      return (equal, Kind.Bool);
    }

    var value = Temp();
    Emit($"{value} = xor i1 {equal}, true");
    return (value, Kind.Bool);
  }

  // Each part as text, joined from the left with `++`.
  private (string Value, Kind Kind) EmitInterpolation(InterpolatedStringExpression e)
  {
    string? joined = null;
    foreach (var part in e.Parts)
    {
      var (value, kind) = EmitExpression(part);
      if (kind == Kind.Never)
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
      Release(joined, Kind.Text);
      Release(text, Kind.Text);
      joined = longer;
    }

    return (joined ?? Text(""), Kind.Text);
  }

  // A value as `string` shows it, taking the value's reference: text as it
  // is, ints, bools and lists through the runtime; null for any other kind.
  private string? AsText(string value, Kind kind)
  {
    if (kind == Kind.Text)
    {
      return value;
    }

    var text = Temp();
    if (kind == Kind.Int)
    {
      Emit($"{text} = call ptr @fors_text_from_int(i64 {value})");
      return text;
    }

    if (kind == Kind.Bool)
    {
      Emit($"{text} = call ptr @fors_text_from_bool(i1 zeroext {value})");
      return text;
    }

    if (kind.IsList)
    {
      Emit($"{text} = call ptr @fors_text_from_list(ptr {value})");
      Release(value, kind);
      return text;
    }

    return null;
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
      return leftKind == Kind.Never ? ("", Kind.Never) : Unsupported("this operator", e.Span);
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
      // an if without an else gives no value here, so its value goes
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
    if (e.Else is null || Joined(thenKind, elseKind) is not { } joined || joined == Kind.None)
    {
      return ("", Kind.None);
    }

    var value = Temp();
    Emit($"{value} = phi {Type(joined)} [ {thenValue}, %{thenEnd} ], [ {elseValue}, %{elseEnd} ]");
    return (value, joined);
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
      if (emitted.Kind == Kind.Never)
      {
        return ("", Kind.Never);
      }

      arguments.Add(emitted);
    }

    if (_functions.TryGetValue(name, out var function))
    {
      if (arguments.Count != function.Parameters.Count
          || arguments.Where((a, i) => !Fits(function.Parameters[i], a.Kind)).Any())
      {
        return Unsupported("this call", e.Span);
      }

      var list = string.Join(", ", arguments.Select((a, i) => $"{Type(function.Parameters[i])} {a.Value}"));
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
        if (printed.Kind == Kind.Int)
        {
          Emit($"call void @fors_print_int(i64 {printed.Value})");
          return ("", Kind.None);
        }

        if (printed.Kind == Kind.Bool)
        {
          Emit($"call void @fors_print_bool(i1 zeroext {printed.Value})");
          return ("", Kind.None);
        }

        if (printed.Kind.IsCounted)
        {
          Emit($"call void @fors_print_{(printed.Kind.IsList ? "list" : "text")}(ptr {printed.Value})");
          Release(printed.Value, printed.Kind);
          return ("", Kind.None);
        }

        break;
      case ("string", [var shown]) when AsText(shown.Value, shown.Kind) is { } text:
        return (text, Kind.Text);
      case ("length", [var measured]) when measured.Kind == Kind.Text:
      {
        var value = Temp();
        Emit($"{value} = call i64 @fors_text_length(ptr {measured.Value})");
        Release(measured.Value, Kind.Text);
        return (value, Kind.Int);
      }
      case ("length", [var measured]) when measured.Kind.IsList:
      {
        var value = LengthOf(measured.Value);
        Release(measured.Value, measured.Kind);
        return (value, Kind.Int);
      }
      case ("push", [var list, var item]) when list.Kind.IsList && item.Kind != Kind.None
                                               && Joined(list.Kind.Item!, item.Kind) is { } itemKind:
        return EmitPush(list.Value, list.Kind, item.Value, itemKind);
      case ("get", _):
        return Unsupported("'get' without '??' (it gives an optional)", e.Span);
    }

    return Unsupported($"'{name}' here", e.Callee.Span);
  }

  // Lists

  // `[a, b]`: a new list of the items' kind, each item's reference handed to
  // the list.
  private (string Value, Kind Kind) EmitList(ListLiteralExpression e)
  {
    var items = new List<string>();
    var itemKind = Kind.Unknown;
    foreach (var element in e.Elements)
    {
      var (value, kind) = EmitExpression(element);
      if (kind == Kind.Never)
      {
        return ("", Kind.Never);
      }

      if (kind == Kind.None || Joined(itemKind, kind) is not { } joined)
      {
        return Unsupported("a list of these values", e.Span);
      }

      itemKind = joined;
      items.Add(value);
    }

    // the checker may know what an empty list will hold
    if (HasUnknown(itemKind) && types.TryGetValue(e, out var type) && KindOf(type) is { IsList: true } known
        && !HasUnknown(known))
    {
      itemKind = known.Item!;
    }

    var list = Temp();
    Emit($"{list} = call ptr @fors_list_new(i64 {Tag(itemKind)}, i64 {items.Count})");
    for (var i = 0; i < items.Count; i++)
    {
      StoreItem(ItemAddress(list, i.ToString(CultureInfo.InvariantCulture)), items[i], itemKind);
    }

    return (list, Kind.ListOf(itemKind));
  }

  // `xs >> push(x)`: a new list, the old one and the item released after.
  private (string Value, Kind Kind) EmitPush(string list, Kind listKind, string item, Kind itemKind)
  {
    var value = Temp();
    var pushed = itemKind.IsCounted
      ? $"@fors_list_push_pointer(ptr {list}, ptr {item}"
      : $"@fors_list_push_value(ptr {list}, i64 {AsInt64(item, itemKind)}";
    Emit($"{value} = call ptr {pushed}, i64 {Tag(itemKind)})");
    Release(list, listKind);
    Discard(item, itemKind);
    return (value, Kind.ListOf(itemKind));
  }

  // `xs >> get(i) ?? fallback`: the item at i, or the fallback (which only
  // runs then) when i is outside the list, negative included.
  private (string Value, Kind Kind) EmitGetOr(Expression listExpression, Expression indexExpression,
    Expression fallbackExpression, Span span)
  {
    var (list, listKind) = EmitExpression(listExpression);
    if (listKind == Kind.Never)
    {
      return ("", Kind.Never);
    }

    var (index, indexKind) = EmitExpression(indexExpression);
    if (indexKind == Kind.Never)
    {
      return ("", Kind.Never);
    }

    if (!listKind.IsList || indexKind != Kind.Int)
    {
      return Unsupported("'get' on this", span);
    }

    var length = LengthOf(list);
    var notNegative = Temp();
    Emit($"{notNegative} = icmp sge i64 {index}, 0");
    var belowLength = Temp();
    Emit($"{belowLength} = icmp slt i64 {index}, {length}");
    var inside = Temp();
    Emit($"{inside} = and i1 {notNegative}, {belowLength}");
    var found = NewLabel("get.found");
    var missing = NewLabel("get.missing");
    var end = NewLabel("get.end");
    Terminate($"br i1 {inside}, label %{found}, label %{missing}");

    StartBlock(found);
    var item = LoadItem(ItemAddress(list, index), listKind.Item!);
    var foundEnd = _label;
    StartBlock(missing, jumpTo: end);

    var (fallback, fallbackKind) = EmitExpression(fallbackExpression);
    var missingEnd = _label;
    var missingLive = !_terminated;
    // the list goes where the two ways meet, after the phi, which LLVM wants
    // first in its block
    StartBlock(end);
    if (!missingLive)
    {
      Release(list, listKind);
      return HasUnknown(listKind.Item!) ? Unsupported("'get' on an empty list", span) : (item, listKind.Item!);
    }

    if (Joined(listKind.Item!, fallbackKind) is not { } kind || HasUnknown(kind) || kind == Kind.None)
    {
      return Unsupported("this fallback for the list's items", fallbackExpression.Span);
    }

    var value = Temp();
    Emit($"{value} = phi {Type(kind)} [ {item}, %{foundEnd} ], [ {fallback}, %{missingEnd} ]");
    Release(list, listKind);
    return (value, kind);
  }

  // The address of a list's item.
  private string ItemAddress(string list, string index)
  {
    var address = Temp();
    Emit($"{address} = getelementptr inbounds %list, ptr {list}, i64 0, i32 3, i64 {index}");
    return address;
  }

  private string LengthOf(string list)
  {
    var address = Temp();
    Emit($"{address} = getelementptr inbounds %list, ptr {list}, i64 0, i32 1");
    var length = Temp();
    Emit($"{length} = load i64, ptr {address}");
    return length;
  }

  // An item taken out of a list: a reference of its own when it is counted.
  private string LoadItem(string address, Kind kind)
  {
    var value = Temp();
    if (kind.IsCounted)
    {
      Emit($"{value} = load ptr, ptr {address}");
      Retain(value, kind);
      return value;
    }

    Emit($"{value} = load i64, ptr {address}");
    if (kind != Kind.Bool)
    {
      return value;
    }

    var flag = Temp();
    Emit($"{flag} = icmp ne i64 {value}, 0");
    return flag;
  }

  private void StoreItem(string address, string value, Kind kind)
  {
    Emit(kind.IsCounted
      ? $"store ptr {value}, ptr {address}"
      : $"store i64 {AsInt64(value, kind)}, ptr {address}");
  }

  // An int or bool as the 8 bytes of an item.
  private string AsInt64(string value, Kind kind)
  {
    if (kind != Kind.Bool)
    {
      return value;
    }

    var widened = Temp();
    Emit($"{widened} = zext i1 {value} to i64");
    return widened;
  }

  // What the runtime knows a list's items by (runtime/src/list.rs): 0 ints
  // (and the items of an empty list, which has none), 1 bools, 2 texts, 3
  // lists.
  private static int Tag(Kind item) => item.Shape switch
  {
    Shape.Bool => 1,
    Shape.Text => 2,
    Shape.List => 3,
    _ => 0,
  };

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

  private void Retain(string value, Kind kind)
  {
    if (kind == Kind.Text && !IsLiteral(value))
    {
      Emit($"call void @fors_text_retain(ptr {value})");
    }
    else if (kind.IsList)
    {
      Emit($"call void @fors_list_retain(ptr {value})");
    }
  }

  private void Release(string value, Kind kind)
  {
    if (kind == Kind.Text && !IsLiteral(value))
    {
      Emit($"call void @fors_text_release(ptr {value})");
    }
    else if (kind.IsList)
    {
      Emit($"call void @fors_list_release(ptr {value})");
    }
  }

  // A text literal's count is -1, so retaining or releasing it does nothing.
  private static bool IsLiteral(string value) => value.StartsWith("@text.", StringComparison.Ordinal);

  // A value nothing takes: its text or list, if it is one, goes.
  private void Discard(string value, Kind kind)
  {
    if (kind.IsCounted)
    {
      Release(value, kind);
    }
  }

  private void ReleaseVariable(Variable variable)
  {
    var value = Temp();
    Emit($"{value} = load ptr, ptr {variable.Pointer}");
    Release(value, variable.Kind);
  }

  private void PushScope()
  {
    _scopes.Add([]);
    _owned.Add([]);
  }

  // Ends the innermost scope, releasing its variables' values (unless the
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

  // Before a jump out of scopes: releases the values of every scope from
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

  // Kinds

  // The kind values of kinds a and b both are: the same kind, with an empty
  // list's unknown items taking the other's; null when they differ.
  private static Kind? Joined(Kind a, Kind b)
  {
    if (a == b || b == Kind.Unknown)
    {
      return a;
    }

    if (a == Kind.Unknown)
    {
      return b;
    }

    return a.IsList && b.IsList && Joined(a.Item!, b.Item!) is { } item ? Kind.ListOf(item) : null;
  }

  // The kind of a value of the checker's type, or null for one the emitter
  // doesn't handle yet.
  private static Kind? KindOf(TypeSymbol type)
  {
    if (type == TypeSymbol.Int)
    {
      return Kind.Int;
    }

    if (type == TypeSymbol.Bool)
    {
      return Kind.Bool;
    }

    if (type == TypeSymbol.String)
    {
      return Kind.Text;
    }

    if (type == TypeSymbol.None)
    {
      return Kind.None;
    }

    if (type == TypeSymbol.Unknown)
    {
      return Kind.Unknown;
    }

    return type is ListTypeSymbol list && KindOf(list.Element) is { } item ? Kind.ListOf(item) : null;
  }

  // Whether a value of kind actual can go where expected is wanted.
  private static bool Fits(Kind expected, Kind actual) => Joined(expected, actual) == expected;

  private static bool HasUnknown(Kind kind) => kind == Kind.Unknown || kind.IsList && HasUnknown(kind.Item!);

  // Names

  private bool IsBuiltin(string name) => !_functions.ContainsKey(name) && Lookup(name) is null;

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
    var zero = kind == Kind.Bool ? "false" : kind.IsCounted ? "null" : "0";
    _globalDefinitions.Append($"{pointer} = internal global {Type(kind)} {zero}\n");
    var variable = new Variable(pointer, kind);
    _globals[name] = variable;
    if (kind.IsCounted)
    {
      _ownedGlobals.Add(variable);
    }

    return variable;
  }

  private Variable Local(string name, Kind kind, bool owned = true)
  {
    var variable = new Variable(Alloca(kind, name), kind, owned);
    _scopes[^1][name] = variable;
    if (kind.IsCounted && owned)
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

  private static string Type(Kind kind) => kind.Shape switch
  {
    Shape.Int => "i64",
    Shape.Bool => "i1",
    Shape.Text or Shape.List => "ptr",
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
