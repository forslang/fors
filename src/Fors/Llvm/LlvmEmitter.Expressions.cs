using System.Globalization;
using Fors.Checking;
using Fors.Syntax;

namespace Fors.Llvm;

// Expressions: each gives a value of the checker's type for it, a reference
// of its own.
internal sealed partial class LlvmEmitter
{
  private V EmitExpression(Expression expression)
  {
    var stage = EnterTrace(expression);
    var value = EmitRaw(expression);
    if (IsDead(value))
    {
      return V.Never;
    }

    // the checker's type, unless it knows less than the value says (in a
    // loop checked before what comes later told it more)
    var result = TypeOf(expression) is { } type && !(HasUnknown(type) && !HasUnknown(value.Type))
      ? Coerce(value, type, expression.Span)
      : value;
    TraceValue(expression, result, stage);
    return result;
  }

  private TypeSymbol? TypeOf(Expression expression) =>
    types.TryGetValue(expression, out var type) ? Bound(type) : null;

  private V EmitRaw(Expression expression)
  {
    switch (expression)
    {
      case IntLiteralExpression e:
        return new V(e.Value.ToString(CultureInfo.InvariantCulture), TypeSymbol.Int);
      case FloatLiteralExpression e:
        return new V($"0x{BitConverter.DoubleToInt64Bits(e.Value):X16}", TypeSymbol.Float);
      case BoolLiteralExpression e:
        return new V(e.Value ? "true" : "false", TypeSymbol.Bool);
      case NoneLiteralExpression:
        return V.None;
      case StringLiteralExpression e:
        return new V(Text(e.Value), TypeSymbol.String);
      case InterpolatedStringExpression e:
        return EmitInterpolation(e);
      case ListLiteralExpression e:
        return EmitList(e);
      case TupleExpression e:
        return EmitTuple(e);
      case ComptimeExpression e:
        return EmitComptime(e);
      case ParenthesizedExpression e:
        return EmitExpression(e.Inner);
      case NameExpression or FieldExpression when TraitFunctionValue(expression) is { } traitFunction:
        return traitFunction;
      case NameExpression e when Moved(e) is { } moved:
        return moved;
      case NameExpression e when SiblingAt(e.Name) is { } sibling:
        return SiblingValue(e.Name, sibling);
      case NameExpression e when Lookup(e.Name) is { } variable:
        return Load(variable);
      case NameExpression e when GenericLocal(e, e.Name) is { } instance:
        return Load(instance);
      case NameExpression or FieldExpression when ValueDeclaredElsewhere(expression) is { } value:
        return Load(value);
      case NameExpression e when TypeOf(e) is EnumTypeSymbol enumType && FindCase(enumType, e.Name) is { } info:
        return EmitCase(enumType, info, [], e.Span);
      case NameExpression e when ProgramFunctionAt(e) is { } function:
        return FunctionValue(e.Name, function);
      case NameExpression e when inputs.GenericFunctionValues.TryGetValue(e, out var generic)
                                 && TypeOf(e) is FunctionTypeSymbol genericType && signatures.ContainsKey(generic):
        // with types nothing told, a block that can only be printed and
        // compared, as nothing can call it
        return genericType.Parameters.Append(genericType.ReturnType).Any(t => t == TypeSymbol.Unknown || HasUnknown(t))
          ? WrapperValue($"generic {e.Name}", $"fn {e.Name}", genericType, e.Span, _ => V.Never)
          : FunctionValue(e.Name, Instance(generic, genericType.Parameters, genericType.ReturnType));
      case NameExpression or FieldExpression
        when ModuleFunctionAt(expression) is { } moduleFunction && TypeOf(expression) is FunctionTypeSymbol functionType
             && !functionType.Parameters.Append(functionType.ReturnType).Any(t => t == TypeSymbol.Unknown || HasUnknown(t)):
        return FunctionValue(moduleFunction.Name,
          Instance(moduleFunction, functionType.Parameters, functionType.ReturnType));
      case NameExpression or FieldExpression when inputs.NativeValues.TryGetValue(expression, out var native):
        return NativeValue(expression, native);
      case NameExpression or FieldExpression
        when TypeOf(expression) is FunctionTypeSymbol { ReturnType: EnumTypeSymbol enumType } caseType
             && FindCase(enumType, expression is NameExpression n ? n.Name : ((FieldExpression)expression).Name) is
               { } caseInfo
             && enumType.ValueTypes(caseInfo).Count == caseType.Parameters.Count:
        return CaseValue(enumType, caseInfo, caseType, expression.Span);
      case LambdaExpression e:
        return EmitLambda(e);
      case EndlessRangeExpression e when TypeOf(e) == TypeSymbol.Range:
        return EmitOpenRange(e);
      case EndlessRangeExpression e:
        return EmitEndlessRange(e);
      case TryExpression e:
        return EmitTry(e);
      case PipedValueExpression when _piped.TryPeek(out var piped):
        return Load(piped);
      case UnaryExpression e:
        return EmitUnary(e);
      case BinaryExpression { Operator: BinaryOperator.And or BinaryOperator.Or } e:
        return EmitAndOr(e);
      case BinaryExpression { Operator: BinaryOperator.Fallback } e:
        return EmitFallback(e);
      case BinaryExpression e:
        return EmitBinary(e);
      case CallExpression e when Checking.SpreadRewrites.TryGet(e, out var rewritten):
        return EmitExpression(rewritten);
      case CallExpression e:
        return EmitCall(e);
      case IfExpression { Bind: null } e:
        return EmitIf(e);
      case IfExpression e:
        return EmitBindingIf(e);
      case BlockExpression e:
        return EmitBlock(e);
      case ForExpression e:
        return EmitFor(e, collect: true);
      case ThenExpression e:
        return EmitThen(e);
      case RangeExpression e:
        return EmitRange(e);
      case FieldExpression e when TypeOf(e) is EnumTypeSymbol enumType && FindCase(enumType, e.Name) is { } info
                                  && info.Types.Count == 0:
        return EmitCase(enumType, info, [], e.Span);
      case FieldExpression e:
        return EmitField(e);
      case WithExpression e:
        return EmitWith(e);
      case MatchExpression e:
        return EmitMatch(e);
      case MapLiteralExpression e:
        return EmitMap(e);
      case OptionalPipeExpression e:
        return EmitOptionalPipe(e);
      case PlaceholderPipeExpression e:
        return EmitPiped(e.Value, e.Stage);
      case FanOutExpression e:
        return EmitFanOut(e);
      case JumpExpression e:
        EmitStatement(e.Jump);
        return V.Never;
      default:
        return Unsupported(Describe(expression), expression.Span);
    }
  }

  private V EmitBlock(BlockExpression block, bool used = true)
  {
    PushScope();
    _blockDepth++;
    var result = V.None;
    var genericLocals = new List<string>();
    for (var i = 0; i < block.Statements.Count; i++)
    {
      var statement = block.Statements[i];
      if (statement is LocalFunctionStatement { Function.TypeParameters.Count: > 0 } generic)
      {
        EmitGenericLocalFunction(generic, block.Statements.Skip(i + 1));
        genericLocals.Add(generic.Function.Name);
        continue;
      }

      // local functions one after another see each other
      if (statement is LocalFunctionStatement && i + 1 < block.Statements.Count
                                               && block.Statements[i + 1] is LocalFunctionStatement)
      {
        var group = block.Statements.Skip(i).TakeWhile(s => s is LocalFunctionStatement)
          .Cast<LocalFunctionStatement>().ToList();
        EmitLocalFunctionGroup(group);
        i += group.Count - 1;
        continue;
      }

      if (i == block.Statements.Count - 1 && statement is ExpressionStatement last
                                          && (used || Unparenthesized(last.Expression) is not ForExpression))
      {
        var before = EnterStatement(statement);
        result = EmitExpression(last.Expression);
        LeaveStatement(before);
      }
      else
      {
        EmitStatement(statement);
      }
    }

    foreach (var name in genericLocals)
    {
      _genericLocals.Remove(name);
    }

    // the block's value is worked out before its variables go
    _blockDepth--;
    PopScope();
    return _f.Terminated ? V.Never : result;
  }

  // `v >> then x { … }`: the body with x bound to the value.
  private V EmitThen(ThenExpression e)
  {
    var value = EmitExpression(e.Value);
    if (IsDead(value))
    {
      return V.Never;
    }

    PushScope();
    _blockDepth++;
    if (e.Pattern is { } pattern)
    {
      BindPattern(value, pattern, mutable: false, top: false);
    }
    else
    {
      var type = Declared(e.VariableSpan) ?? value.Type;
      Store(Local(e.Variable, type), Coerce(value, type, e.VariableSpan));
    }

    var result = EmitBlock(e.Body);
    _blockDepth--;
    PopScope();
    return _f.Terminated ? V.Never : result;
  }

  private V EmitUnary(UnaryExpression e)
  {
    var operand = EmitExpression(e.Operand);
    if (IsDead(operand))
    {
      return V.Never;
    }

    if (e.Operator == UnaryOperator.Negate && operand.Type == TypeSymbol.Int)
    {
      return new V(Checked("ssub", "0", operand.Ir, e.Span), TypeSymbol.Int);
    }

    var value = Temp();
    if (e.Operator == UnaryOperator.Negate && operand.Type == TypeSymbol.Float)
    {
      Emit($"{value} = fneg double {operand.Ir}");
      return new V(value, TypeSymbol.Float);
    }

    if (e.Operator == UnaryOperator.Not && operand.Type == TypeSymbol.Bool)
    {
      Emit($"{value} = xor i1 {operand.Ir}, true");
      return new V(value, TypeSymbol.Bool);
    }

    return Unsupported("this operator", e.Span);
  }

  private V EmitBinary(BinaryExpression e)
  {
    var left = EmitExpression(e.Left);
    if (IsDead(left))
    {
      return V.Never;
    }

    var right = EmitExpression(e.Right);
    if (IsDead(right))
    {
      return V.Never;
    }

    switch (e.Operator)
    {
      case BinaryOperator.Equal or BinaryOperator.NotEqual:
        return EmitEquality(e, left, right);
      // bytes have text's block, which concat joins byte by byte. The
      // left side is taken over: when nothing else holds it (`out ++ piece
      // => out`, its variable handing it over), the right side is added in
      // its own block
      case BinaryOperator.Concat when left.Type == TypeSymbol.String || left.Type == TypeSymbol.Bytes:
      {
        var joined = Temp();
        Emit($"{joined} = call ptr @fors_text_append_owned(ptr {left.Ir}, ptr {right.Ir})");
        Release(right);
        return new V(joined, left.Type);
      }
      case BinaryOperator.Concat when TypeOf(e) is ListTypeSymbol listType:
      {
        var joined = Temp();
        Emit($"{joined} = call ptr @fors_list_concat_owned(ptr {left.Ir}, ptr {right.Ir}, ptr {Desc(listType.Element)})");
        Release(right);
        return new V(joined, listType);
      }
      case BinaryOperator.Less or BinaryOperator.Greater or BinaryOperator.LessEqual or BinaryOperator.GreaterEqual:
      {
        var condition = e.Operator switch
        {
          BinaryOperator.Less => "slt",
          BinaryOperator.Greater => "sgt",
          BinaryOperator.LessEqual => "sle",
          _ => "sge",
        };
        var value = Temp();
        if (left.Type == TypeSymbol.Int)
        {
          Emit($"{value} = icmp {condition} i64 {left.Ir}, {right.Ir}");
        }
        else
        {
          var order = Compare(left, Coerce(right, left.Type, e.Right.Span));
          Emit($"{value} = icmp {condition} i64 {order}, 0");
          Release(left);
          Release(right);
        }

        return new V(value, TypeSymbol.Bool);
      }
    }

    if (left.Type == TypeSymbol.Int && right.Type == TypeSymbol.Int)
    {
      switch (e.Operator)
      {
        case BinaryOperator.Add:
          return new V(Checked("sadd", left.Ir, right.Ir, e.Span), TypeSymbol.Int);
        case BinaryOperator.Subtract:
          return new V(Checked("ssub", left.Ir, right.Ir, e.Span), TypeSymbol.Int);
        case BinaryOperator.Multiply:
          return new V(Checked("smul", left.Ir, right.Ir, e.Span), TypeSymbol.Int);
        case BinaryOperator.Divide or BinaryOperator.Remainder:
          return new V(Divide(e.Operator == BinaryOperator.Divide ? "sdiv" : "srem", left.Ir, right.Ir, e.Span),
            TypeSymbol.Int);
      }
    }

    if (left.Type == TypeSymbol.Float && right.Type == TypeSymbol.Float)
    {
      var instruction = e.Operator switch
      {
        BinaryOperator.Add => "fadd",
        BinaryOperator.Subtract => "fsub",
        BinaryOperator.Multiply => "fmul",
        BinaryOperator.Divide => "fdiv",
        BinaryOperator.Remainder => "frem",
        _ => null,
      };
      if (instruction is not null)
      {
        var value = Temp();
        Emit($"{value} = {instruction} double {left.Ir}, {right.Ir}");
        return new V(value, TypeSymbol.Float);
      }
    }

    return Unsupported("this operator on these values", e.Span);
  }

  // `==` and `!=`: two values of one type (an optional and its type, or
  // none, are made one), released after.
  private V EmitEquality(BinaryExpression e, V left, V right)
  {
    string equal;
    if (IsVoid(right.Type) && left.Type is OptionalTypeSymbol || IsVoid(left.Type) && right.Type is OptionalTypeSymbol)
    {
      var optional = IsVoid(right.Type) ? left : right;
      var present = IsPresent(optional);
      equal = Temp();
      Emit($"{equal} = xor i1 {present}, true");
      Release(optional);
    }
    else
    {
      if (left.Type != right.Type)
      {
        if (right.Type is OptionalTypeSymbol && left.Type is not OptionalTypeSymbol)
        {
          left = Coerce(left, right.Type, e.Left.Span);
        }
        else
        {
          right = Coerce(right, left.Type, e.Right.Span);
        }
      }

      if (IsDead(left) || IsDead(right))
      {
        return V.Never;
      }

      equal = Equal(left, right);
      Release(left);
      Release(right);
    }

    if (e.Operator == BinaryOperator.Equal)
    {
      return new V(equal, TypeSymbol.Bool);
    }

    var value = Temp();
    Emit($"{value} = xor i1 {equal}, true");
    return new V(value, TypeSymbol.Bool);
  }

  // The right side runs only when it decides the answer.
  private V EmitAndOr(BinaryExpression e)
  {
    var isAnd = e.Operator == BinaryOperator.And;
    var left = EmitExpression(e.Left);
    if (IsDead(left))
    {
      return V.Never;
    }

    var leftEnd = _f.Label;
    var rightStart = NewLabel(isAnd ? "and.right" : "or.right");
    var end = NewLabel(isAnd ? "and.end" : "or.end");
    Terminate(isAnd
      ? $"br i1 {left.Ir}, label %{rightStart}, label %{end}"
      : $"br i1 {left.Ir}, label %{end}, label %{rightStart}");
    StartBlock(rightStart);
    var right = EmitExpression(e.Right);
    var rightEnd = _f.Label;
    var rightLive = !IsDead(right);
    StartBlock(end);
    var shortCut = isAnd ? "false" : "true";
    if (!rightLive)
    {
      return new V(shortCut, TypeSymbol.Bool);
    }

    var value = Temp();
    Emit($"{value} = phi i1 [ {shortCut}, %{leftEnd} ], [ {right.Ir}, %{rightEnd} ]");
    return new V(value, TypeSymbol.Bool);
  }

  // `a ?? b`: a's value, or b (which only runs then) when a is none.
  private V EmitFallback(BinaryExpression e)
  {
    var left = EmitExpression(e.Left);
    if (IsDead(left))
    {
      return V.Never;
    }

    var type = TypeOf(e) ?? left.Type;
    if (IsResult(left.Type))
    {
      return Branch(IsOk(left), type, () => CaseValue(left, 0), () =>
      {
        Release(left);
        return EmitExpression(e.Right);
      }, e.Span);
    }

    if (left.Type is not OptionalTypeSymbol)
    {
      if (!IsVoid(left.Type))
      {
        return left;
      }

      return EmitExpression(e.Right);
    }

    return Branch(IsPresent(left), type,
      () => Unwrap(left),
      () => EmitExpression(e.Right),
      e.Span);
  }

  // A value from one of two ways, by a condition: each way's value as the
  // type, joined where the ways meet (a way that jumps away gives none).
  private V Branch(string condition, TypeSymbol type, Func<V> whenTrue, Func<V> whenFalse, Span span)
  {
    var yes = NewLabel("then");
    var no = NewLabel("else");
    var end = NewLabel("end");
    Terminate($"br i1 {condition}, label %{yes}, label %{no}");
    StartBlock(yes);
    var first = Coerce(whenTrue(), type, span);
    var firstEnd = _f.Label;
    var firstLive = !IsDead(first);
    StartBlock(no, jumpTo: end);
    var second = Coerce(whenFalse(), type, span);
    var secondEnd = _f.Label;
    var secondLive = !IsDead(second);
    StartBlock(end);
    return Join(type, (first, firstEnd, firstLive), (second, secondEnd, secondLive));
  }

  private V Join(TypeSymbol type, params (V Value, string Label, bool Live)[] ways)
  {
    var live = ways.Where(w => w.Live).ToList();
    if (live.Count == 0)
    {
      Terminate("unreachable");
      return V.Never;
    }

    if (IsVoid(type))
    {
      return new V("false", type);
    }

    if (live.Count == 1)
    {
      return live[0].Value with { Type = type };
    }

    var value = Temp();
    var incoming = string.Join(", ", live.Select(w => $"[ {w.Value.Ir}, %{w.Label} ]"));
    Emit($"{value} = phi {Ir(type)} {incoming}");
    return new V(value, type);
  }

  private V EmitIf(IfExpression e)
  {
    var condition = EmitExpression(e.Condition);
    if (IsDead(condition))
    {
      return V.Never;
    }

    var type = TypeOf(e) ?? TypeSymbol.None;
    return Branch(condition.Ir, type,
      () => DiscardIfVoid(EmitBlock(e.Then, used: !IsVoid(type)), type),
      () => e.Else is null ? new V(Zero(type), type) : DiscardIfVoid(EmitExpression(e.Else), type),
      e.Span);
  }

  // A branch's value where the whole gives none (an if used as a
  // statement) goes.
  private V DiscardIfVoid(V value, TypeSymbol type)
  {
    if (IsVoid(type) && !IsDead(value))
    {
      Discard(value);
      return V.None;
    }

    return value;
  }

  // `if value -> name { … } else { … }`: the then-branch with name bound to
  // the optional's value, the else-branch when it is none.
  private V EmitBindingIf(IfExpression e)
  {
    var value = EmitExpression(e.Condition);
    if (IsDead(value))
    {
      return V.Never;
    }

    if (value.Type is not OptionalTypeSymbol)
    {
      value = Coerce(value, TypeSymbol.Optional(value.Type), e.Condition.Span);
    }

    var type = TypeOf(e) ?? TypeSymbol.None;
    return Branch(IsPresent(value), type,
      () =>
      {
        PushScope();
        _blockDepth++;
        var inner = Unwrap(value);
        var bound = e.BindSpan is { } span ? Declared(span) ?? inner.Type : inner.Type;
        Store(Local(e.Bind!, bound), Coerce(inner, bound, e.Condition.Span));
        var result = DiscardIfVoid(EmitBlock(e.Then, used: !IsVoid(type)), type);
        _blockDepth--;
        PopScope();
        return _f.Terminated ? V.Never : result;
      },
      () => e.Else is null ? new V(Zero(type), type) : DiscardIfVoid(EmitExpression(e.Else), type),
      e.Span);
  }

  // `value ?>> stage`: none when the value is none, otherwise the stage with
  // the value where its `_` stands.
  private V EmitOptionalPipe(OptionalPipeExpression e)
  {
    var value = EmitExpression(e.Value);
    if (IsDead(value))
    {
      return V.Never;
    }

    var type = TypeOf(e) ?? TypeSymbol.None;
    if (IsResult(value.Type))
    {
      return ResultPipe(value, e.Stage, type, e.Span);
    }

    if (value.Type is not OptionalTypeSymbol)
    {
      return IsVoid(value.Type) ? new V(Zero(type), type) : RunStage(value, e.Stage);
    }

    return Branch(IsPresent(value), type, () => RunStage(Unwrap(value), e.Stage), () => new V(Zero(type), type),
      e.Span);
  }

  // `x >> f(1, _)`: the stage with the value where its `_` stands.
  private V EmitPiped(Expression valueExpression, Expression stage)
  {
    var value = EmitExpression(valueExpression);
    return IsDead(value) ? V.Never : RunStage(value, stage);
  }

  // A stage run with the value (taken over) held where its `_` reads it.
  private V RunStage(V value, Expression stage)
  {
    PushScope();
    var held = Local("piped", value.Type);
    Store(held, value);
    _piped.Push(held);
    var result = EmitExpression(stage);
    _piped.Pop();
    PopScope();
    return _f.Terminated ? V.Never : result;
  }

  // `x >> (f, g)`: the value worked out once and held where each stage's
  // stand-in reads it, the stages' values a tuple.
  private V EmitFanOut(FanOutExpression e)
  {
    if (TypeOf(e) is not TupleTypeSymbol type)
    {
      return Unsupported("this fan-out", e.Span);
    }

    var value = EmitExpression(e.Value);
    if (IsDead(value))
    {
      return V.Never;
    }

    PushScope();
    var held = Local("piped", value.Type);
    Store(held, value);
    _piped.Push(held);
    var tuple = Zero(type);
    for (var i = 0; i < e.Stages.Count && !_f.Terminated; i++)
    {
      var item = Coerce(EmitExpression(e.Stages[i]), type.Elements[i], e.Stages[i].Span);
      if (IsDead(item))
      {
        break;
      }

      var next = Temp();
      Emit($"{next} = insertvalue {Ir(type)} {tuple}, {Ir(type.Elements[i])} {item.Ir}, {i}");
      tuple = next;
    }

    _piped.Pop();
    PopScope();
    return _f.Terminated ? V.Never : new V(tuple, type);
  }

  // Each part as text, written into one builder.
  private V EmitInterpolation(InterpolatedStringExpression e)
  {
    var builder = Temp();
    Emit($"{builder} = call ptr @fors_builder_new()");
    foreach (var part in e.Parts)
    {
      var value = EmitExpression(part);
      if (IsDead(value))
      {
        return V.Never;
      }

      if (value.Type == TypeSymbol.String)
      {
        Emit($"call void @fors_write_text(ptr {builder}, ptr {value.Ir})");
      }
      else
      {
        Write(builder, value);
      }

      Release(value);
    }

    var text = Temp();
    Emit($"{text} = call ptr @fors_builder_finish(ptr {builder})");
    return new V(text, TypeSymbol.String);
  }

  // `a..b` as a value: its start and its end, not included.
  private V EmitRange(RangeExpression e)
  {
    var start = EmitExpression(e.Start);
    var end = EmitExpression(e.End);
    if (IsDead(start) || IsDead(end))
    {
      return V.Never;
    }

    var last = e.Inclusive ? Checked("sadd", end.Ir, "1", e.Span) : end.Ir;
    var first = Temp();
    Emit($"{first} = insertvalue {{ i64, i64 }} zeroinitializer, i64 {start.Ir}, 0");
    var range = Temp();
    Emit($"{range} = insertvalue {{ i64, i64 }} {first}, i64 {last}, 1");
    return new V(range, TypeSymbol.Range);
  }

  // `a..` where a range is expected (`slice(2..)`): a range whose end is
  // the largest int, as the VM makes it.
  private V EmitOpenRange(EndlessRangeExpression e)
  {
    var start = EmitExpression(e.Start);
    if (IsDead(start))
    {
      return V.Never;
    }

    var first = Temp();
    Emit($"{first} = insertvalue {{ i64, i64 }} zeroinitializer, i64 {start.Ir}, 0");
    var range = Temp();
    Emit($"{range} = insertvalue {{ i64, i64 }} {first}, i64 {long.MaxValue}, 1");
    return new V(range, TypeSymbol.Range);
  }

  // Lists

  // `[a, b]`: a new list of the checker's item type, each item's reference
  // handed to the list.
  private V EmitList(ListLiteralExpression e)
  {
    var type = TypeOf(e) as ListTypeSymbol ?? new ListTypeSymbol(TypeSymbol.Unknown);
    var items = new List<V>();
    foreach (var element in e.Elements)
    {
      var value = Coerce(EmitExpression(element), type.Element, element.Span);
      if (IsDead(value))
      {
        return V.Never;
      }

      items.Add(value);
    }

    var list = Temp();
    Emit($"{list} = call ptr @fors_list_new(ptr {Desc(type.Element)}, i64 {items.Count})");
    for (var i = 0; i < items.Count; i++)
    {
      var address = ItemAddress(list, i.ToString(CultureInfo.InvariantCulture), type.Element);
      Emit($"store {Ir(type.Element)} {items[i].Ir}, ptr {address}");
    }

    return new V(list, type);
  }

  // Calls

  // What a call that makes a struct or an enum case makes: the struct's
  // type, or the enum's type with the case; null for any other call.
  private object? Creation(CallExpression e)
  {
    var resultType = TypeOf(e);
    if (CalleeName(e.Callee) is not { } calleeName || (e.Callee is not FieldExpression
                                                       && (Lookup(calleeName) is not null
                                                           || _functions.ContainsKey(calleeName))))
    {
      return null;
    }

    if (resultType is StructTypeSymbol structType
        && (structType.Name == calleeName
            || HiddenTypeNames.Find(calleeName) is StructDefinition hidden
            && hidden.Declaration == structType.Definition.Declaration))
    {
      return structType;
    }

    return resultType is EnumTypeSymbol enumType && FindCase(enumType, calleeName) is { } info
      ? (enumType, info)
      : null;
  }

  private V EmitCall(CallExpression e)
  {
    var resultType = TypeOf(e);
    switch (Creation(e))
    {
      case StructTypeSymbol structType:
        return EmitStruct(structType, e.Arguments, e.Span);
      case (EnumTypeSymbol enumType, EnumCaseInfo info):
        return EmitCase(enumType, info, e.Arguments, e.Span);
    }

    // a trait's function: the impl's for the type it is used with
    if (inputs.TraitTargets.TryGetValue(e.Callee, out var traitTarget) && ImplFunction(traitTarget) is { } impl)
    {
      return EmitArguments(e) is { } values ? CallFunction(Instance(impl, e, values), values, e) : V.Never;
    }

    // a function the checker resolved: the program's own, or one of a
    // module it uses
    if (inputs.FunctionTargets.TryGetValue(e, out var declaration)
        && (_byDeclaration.ContainsKey(declaration) || signatures.ContainsKey(declaration)))
    {
      if (EmitArguments(e) is not { } values)
      {
        return V.Never;
      }

      if (SearchOf(declaration) is { } search && values is [var searched, var key])
      {
        return Search(searched, key, search == "map_find", e.Span);
      }

      return CallFunction(_byDeclaration.GetValueOrDefault(declaration) ?? Instance(declaration, e, values), values, e);
    }

    // a native, or a function of the standard library written in Fors
    if (inputs.Natives.TryGetValue(e, out var target))
    {
      if (EmitArguments(e) is not { } values)
      {
        return V.Never;
      }

      if (inputs.Bodies.TryGetValue(target, out var body))
      {
        return CallFunction(Instance(body, e, values), values, e);
      }

      // what a parameter of a plain type takes is held as that type (a
      // narrowed optional unwrapped; anything else, passed through unknown,
      // refused)
      for (var i = 0; i < values.Count && i < target.Parameters.Count; i++)
      {
        if (target.Parameters[i].Type is NamedType { Name: "int" or "float" or "string" or "bool", Arguments: null or [] }
            plain)
        {
          values[i] = Coerce(values[i], plain.Name switch
          {
            "int" => TypeSymbol.Int,
            "float" => TypeSymbol.Float,
            "string" => TypeSymbol.String,
            _ => TypeSymbol.Bool,
          }, i < e.Arguments.Count ? e.Arguments[i].Span : e.Span);
          if (IsDead(values[i]))
          {
            return V.Never;
          }
        }
      }

      var module = inputs.Modules.GetValueOrDefault(target);
      return EmitBuiltin(module is null ? target.Name : $"{module}.{target.Name}", values, e, resultType);
    }

    // a function of the group whose body this is: its code, with this block
    if (e.Callee is NameExpression { Name: var siblingName } && SiblingAt(siblingName) is { } groupSibling)
    {
      if (EmitArguments(e) is not { } siblingArguments)
      {
        return V.Never;
      }

      return CallCode(groupSibling.Code, new V("%env", groupSibling.Type), groupSibling.Type, siblingArguments, e,
        releaseBlock: false);
    }

    // a generic local function: the copy for this call's types
    if (e.Callee is NameExpression { Name: var localName } && Lookup(localName) is null
                                                            && GenericLocal(e, localName) is { } instance)
    {
      var copy = Load(instance);
      return EmitArguments(e) is { } values ? CallValue(copy, values, e) : V.Never;
    }

    // a function value: a variable holding one, or any expression giving one
    if (e.Callee is not NameExpression { Name: var name } || Lookup(name) is not null)
    {
      // a function value the function is lent (a local function calling
      // itself, or one it copied in) needn't be held for its call, which
      // lets the call be a tail call
      var lent = e.Callee is NameExpression { Name: var lentName } && Lookup(lentName) is { Owned: false } variable
                 && variable.Type is FunctionTypeSymbol && _f.TailCalls.Contains(e)
        ? variable
        : null;
      var callee = lent is not null ? Load(lent, retain: false) : EmitExpression(e.Callee);
      if (IsDead(callee))
      {
        return V.Never;
      }

      if (callee.Type is not FunctionTypeSymbol)
      {
        Discard(callee);
        return Unsupported("calling this", e.Callee.Span);
      }

      var values = new List<V>();
      foreach (var argument in e.Arguments)
      {
        var emitted = EmitExpression(argument);
        if (IsDead(emitted))
        {
          return V.Never;
        }

        values.Add(emitted);
      }

      return lent is not null
        ? CallCode(code: null, callee, (FunctionTypeSymbol)callee.Type, values, e, releaseBlock: false)
        : CallValue(callee, values, e);
    }

    var arguments = new List<V>();
    foreach (var argument in e.Arguments)
    {
      var emitted = EmitExpression(argument);
      if (IsDead(emitted))
      {
        return V.Never;
      }

      arguments.Add(emitted);
    }

    // in a standard function, the other functions of its module come first
    var function = _siblings is not null && _siblings.TryGetValue(name, out var sibling)
      ? Instance(sibling, e, arguments)
      : _functions.GetValueOrDefault(name) ?? (_generics.TryGetValue(name, out var generic)
        ? Instance(generic.Declaration, e, arguments)
        : null);
    if (function is not null)
    {
      return CallFunction(function, arguments, e);
    }

    return EmitBuiltin(name, arguments, e, resultType);
  }

  // `1..`: the sequence of ints from the start, as std.seqs.count_from
  // gives it.
  private V EmitEndlessRange(EndlessRangeExpression e)
  {
    if (SeqStage("seq_count_from") is not { } countFrom)
    {
      return Unsupported("this endless range", e.Span);
    }

    var start = EmitExpression(e.Start);
    return IsDead(start)
      ? V.Never
      : CallFunction(Instance(countFrom, [TypeSymbol.Int], TypeOf(e)), [start], e.Span);
  }

  // The Fors twin of a `std.system.seq_…` native: std.seqs's own function
  // of that name.
  private FunctionDeclaration? SeqStage(string name) =>
    inputs.ModulePrograms.SelectMany(p => p.Functions)
      .FirstOrDefault(f => f.Name == name && f.Span.Start.File is { } file && Pipeline.IsStandardLibraryFile(file));

  // A module's value read from another file (`limit` brought in by `use`,
  // or `common.limit`): the global its bind made.
  private Variable? ValueDeclaredElsewhere(Expression expression) =>
    DefinitionOf(expression) is { } definition && _valueAt.TryGetValue(definition, out var value) ? value : null;

  // One of the main file's functions used as a value: by its name, unless
  // the checker found the name declared elsewhere (a module's own private
  // function of the same name, used in the module's code).
  private Function? ProgramFunctionAt(NameExpression e)
  {
    if (!_functions.TryGetValue(e.Name, out var function))
    {
      return null;
    }

    if (DefinitionOf(e) is not { } definition)
    {
      return function;
    }

    return _byDeclaration.Any(p => ReferenceEquals(p.Value, function) && p.Key.NameSpan == definition)
      ? function
      : null;
  }

  // A module's function used as a value (`common.half`, or `half` brought
  // in by `use`): its declaration.
  private FunctionDeclaration? ModuleFunctionAt(Expression expression)
  {
    if (DefinitionOf(expression) is not { } definition)
    {
      return null;
    }

    if (_moduleFunctions is null)
    {
      _moduleFunctions = [];
      foreach (var function in inputs.ModulePrograms.SelectMany(p => p.Functions).Where(signatures.ContainsKey))
      {
        _moduleFunctions.TryAdd(function.NameSpan, function);
      }
    }

    return _moduleFunctions.GetValueOrDefault(definition);
  }

  // The modules' functions by where their names are declared.
  private Dictionary<Span, FunctionDeclaration>? _moduleFunctions;

  // Where a name from another file is declared, as the checker resolved it.
  private Span? DefinitionOf(Expression expression)
  {
    var span = expression is FieldExpression field
      ? new Span(field.Span.End with { Index = field.Span.End.Index - field.Name.Length,
        Column = field.Span.End.Column - field.Name.Length }, field.Span.End)
      : expression.Span;
    return inputs.UseDefinitions.TryGetValue(span, out var definition)
           || inputs.UseDefinitions.TryGetValue(expression.Span, out definition)
      ? definition
      : null;
  }

  // The name a callee ends in: `f`, or `Point` in `common.Point`.
  private static string? CalleeName(Expression callee) => callee switch
  {
    NameExpression name => name.Name,
    FieldExpression field => field.Name,
    _ => null,
  };

  // Each argument's value, or null when one never finishes.
  private List<V>? EmitArguments(CallExpression e)
  {
    var values = new List<V>();
    foreach (var argument in e.Arguments)
    {
      var emitted = EmitExpression(argument);
      if (IsDead(emitted))
      {
        return null;
      }

      values.Add(emitted);
    }

    return values;
  }

  // A direct call of one of the program's (or the standard library's)
  // functions, which borrows the arguments; they are released after.
  private V CallFunction(Function function, IReadOnlyList<V> arguments, CallExpression e) =>
    CallFunction(function, arguments, e.Span, e);

  private V CallFunction(Function function, IReadOnlyList<V> arguments, Span span, CallExpression? call = null)
  {
    {
      if (arguments.Count != function.Type.Parameters.Count)
      {
        return Unsupported("this call", span);
      }

      var passed = new List<V>();
      for (var i = 0; i < arguments.Count; i++)
      {
        var converted = Coerce(arguments[i], function.Type.Parameters[i], span);
        if (IsDead(converted))
        {
          return V.Never;
        }

        passed.Add(converted);
      }

      var list = string.Join(", ", passed.Select(a => $"{Ir(a.Type)} {a.Ir}"));
      var returns = function.Type.ReturnType;
      var entering = function.Library && !_f.Library;
      if (call is not null && !entering && IsTailCall(call, returns))
      {
        return TailCall(function.Symbol, [.. function.Type.Parameters.Select(Ir)], list, returns);
      }

      CheckStack(span);
      var saved = EnterLibrary(entering, span);
      var result = new V("false", returns);
      if (IsVoid(returns))
      {
        Emit($"call void {function.Symbol}({list})");
      }
      else
      {
        var value = Temp();
        Emit($"{value} = call {Ir(returns)} {function.Symbol}({list})");
        result = new V(value, returns);
      }

      LeaveLibrary(saved);
      CheckFailing();

      // the function owns them now, and releases them when it ends

      if (returns == TypeSymbol.Never)
      {
        Terminate("unreachable");
        return V.Never;
      }

      return result;
    }
  }

  private V EmitBuiltin(string name, List<V> arguments, CallExpression e, TypeSymbol? resultType)
  {
    if (Wasm)
    {
      RefuseOutsideWasm(name, e);
    }

    // a sequence stage: its twin written in Fors in std.seqs
    if (name.StartsWith("std.system.seq_", StringComparison.Ordinal) && SeqStage(name["std.system.".Length..]) is { }
          stage)
    {
      return CallFunction(Instance(stage, e, arguments), arguments, e);
    }

    if ((EmitCollectionBuiltin(name, arguments, e, resultType) ?? EmitTextBuiltin(name, arguments, e, resultType)
         ?? EmitSystemBuiltin(name, arguments, e, resultType) ?? EmitBinaryBuiltin(name, arguments, e, resultType)
         ?? EmitTaskBuiltin(name, arguments, e, resultType) ?? EmitJsBuiltin(name, arguments, e))
        is { } handled)
    {
      return handled;
    }

    switch (name, arguments)
    {
      case ("print", [var printed]):
        if (printed.Type == TypeSymbol.Int)
        {
          Emit($"call void @fors_print_int(i64 {printed.Ir})");
        }
        else if (printed.Type == TypeSymbol.Bool)
        {
          Emit($"call void @fors_print_bool(i1 zeroext {printed.Ir})");
        }
        else
        {
          var text = AsText(printed);
          Emit($"call void @fors_print_text(ptr {text.Ir})");
          Release(text);
        }

        return V.None;
      case ("string", [var shown]):
        return AsText(shown);
      case ("length", [var measured]) when measured.Type == TypeSymbol.String:
      {
        var value = Temp();
        Emit($"{value} = call i64 @fors_text_length(ptr {measured.Ir})");
        Release(measured);
        return new V(value, TypeSymbol.Int);
      }
      case ("length", [{ Type: ListTypeSymbol } measured]):
      {
        var value = LengthOf(measured.Ir);
        Release(measured);
        return new V(value, TypeSymbol.Int);
      }
      case ("length", [var measured]) when measured.Type == TypeSymbol.Range:
      {
        var start = ExtractItem(measured, 0);
        var end = ExtractItem(measured, 1);
        var difference = Checked("ssub", end.Ir, start.Ir, e.Span);
        var positive = Temp();
        Emit($"{positive} = icmp sgt i64 {difference}, 0");
        var value = Temp();
        Emit($"{value} = select i1 {positive}, i64 {difference}, i64 0");
        return new V(value, TypeSymbol.Int);
      }
      case ("push", [{ Type: ListTypeSymbol } list, var item]) when resultType is ListTypeSymbol pushedType:
      {
        var converted = Coerce(item, pushedType.Element, e.Span);
        if (IsDead(converted))
        {
          return V.Never;
        }

        // A built-in owns its arguments, so the list is taken over: it grows in
        // place when nothing else holds it (a variable's last read handed it
        // over, as in `items >> push(x) -> more`), and is copied otherwise.
        var slot = Spill(converted);
        var value = Temp();
        Emit($"{value} = call ptr @fors_list_push_owned(ptr {list.Ir}, ptr {slot}, ptr {Desc(pushedType.Element)})");
        Release(converted);
        return new V(value, pushedType);
      }
      case ("get", [{ Type: ListTypeSymbol listType } list, var index]) when index.Type == TypeSymbol.Int:
        return ItemAt(list, listType, index.Ir, resultType, e.Span);
      case ("last", [{ Type: ListTypeSymbol listType } list]):
      {
        var length = LengthOf(list.Ir);
        var index = Temp();
        Emit($"{index} = sub i64 {length}, 1");
        return ItemAt(list, listType, index, resultType, e.Span);
      }
      case ("get", [var range, var index]) when range.Type == TypeSymbol.Range && index.Type == TypeSymbol.Int:
        return RangeItem(range, index.Ir);
      case ("last", [var range]) when range.Type == TypeSymbol.Range:
      {
        // a range that isn't empty ends at end - 1
        var start = ExtractItem(range, 0);
        var end = ExtractItem(range, 1);
        var nonEmpty = Temp();
        Emit($"{nonEmpty} = icmp sgt i64 {end.Ir}, {start.Ir}");
        var number = Temp();
        Emit($"{number} = sub i64 {end.Ir}, 1");
        return OptionalInt(nonEmpty, number);
      }
      case ("float", [var number]) when number.Type == TypeSymbol.Int:
      {
        var value = Temp();
        Emit($"{value} = sitofp i64 {number.Ir} to double");
        return new V(value, TypeSymbol.Float);
      }
      case ("float", [var number]) when number.Type == TypeSymbol.Float:
        return number;
    }

    foreach (var argument in arguments)
    {
      Discard(argument);
    }

    return Unsupported($"'{name}' here", e.Callee.Span);
  }

  // The item at an index, as an optional: none outside the list, negative
  // indices included. The list is released after.
  // A range's number at an index, as get gives it: none outside it
  // (negative indices included, and one whose number would pass 64 bits).
  private V RangeItem(V range, string index)
  {
    var start = ExtractItem(range, 0);
    var end = ExtractItem(range, 1);
    var sum = Temp();
    Emit($"{sum} = call {{ i64, i1 }} @llvm.sadd.with.overflow.i64(i64 {start.Ir}, i64 {index})");
    var number = Temp();
    Emit($"{number} = extractvalue {{ i64, i1 }} {sum}, 0");
    var overflow = Temp();
    Emit($"{overflow} = extractvalue {{ i64, i1 }} {sum}, 1");
    var notNegative = Temp();
    Emit($"{notNegative} = icmp sge i64 {index}, 0");
    var beforeEnd = Temp();
    Emit($"{beforeEnd} = icmp slt i64 {number}, {end.Ir}");
    var fits = Temp();
    Emit($"{fits} = xor i1 {overflow}, true");
    var some = Temp();
    Emit($"{some} = and i1 {notNegative}, {beforeEnd}");
    var inside = Temp();
    Emit($"{inside} = and i1 {some}, {fits}");
    return OptionalInt(inside, number);
  }

  // An int? that has the number when present holds.
  private V OptionalInt(string present, string number)
  {
    var type = TypeSymbol.Optional(TypeSymbol.Int);
    var flagged = Temp();
    Emit($"{flagged} = insertvalue {Ir(type)} zeroinitializer, i1 {present}, 0");
    var value = Temp();
    Emit($"{value} = insertvalue {Ir(type)} {flagged}, i64 {number}, 1");
    return new V(value, type);
  }

  private V ItemAt(V list, ListTypeSymbol listType, string index, TypeSymbol? resultType, Span span)
  {
    // items of a type nothing told (`[] >> lists.first`): natively only an
    // empty list has them, so the item is none
    if ((resultType as OptionalTypeSymbol ?? TypeSymbol.Optional(listType.Element)) is not OptionalTypeSymbol type)
    {
      Release(list);
      return V.None;
    }

    var length = LengthOf(list.Ir);
    var notNegative = Temp();
    Emit($"{notNegative} = icmp sge i64 {index}, 0");
    var belowLength = Temp();
    Emit($"{belowLength} = icmp slt i64 {index}, {length}");
    var inside = Temp();
    Emit($"{inside} = and i1 {notNegative}, {belowLength}");
    var result = Branch(inside, type,
      () => LoadItem(ItemAddress(list.Ir, index, listType.Element), listType.Element),
      () => new V(Zero(type), type),
      span);
    Release(list);
    return result;
  }
}
