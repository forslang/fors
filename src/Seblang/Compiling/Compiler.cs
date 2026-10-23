using System.Diagnostics;
using Seblang.Bytecode;
using Seblang.Runtime;
using Seblang.Syntax;

namespace Seblang.Compiling;

internal class Compiler(ProgramNode program, DiagnosticBag diagnostics)
{
  private sealed record Global(int Slot, bool Mutable);

  private readonly ProgramNode _program = program;

  private readonly DiagnosticBag _diagnostics = diagnostics;

  private readonly Chunk _chunk = new();

  private readonly Dictionary<string, Global> _globals = new();

  private int _globalCount;

  private int _blockDepth;

  public Chunk Compile()
  {
    foreach (var statement in _program.Statements)
    {
      CompileStatement(statement);
    }

    if (_program.Functions.Any())
    {
      _diagnostics.Report("functions are not supported yet", _program.Functions[0].Span);
    }

    _chunk.GlobalCount = _globalCount;
    return _chunk;
  }

  private void CompileStatement(Statement statement)
  {
    switch (statement)
    {
      case ExpressionStatement s:
        CompileExpression(s.Expression);
        _chunk.Add(OpCode.Pop, s.Span);
        break;
      case BindStatement s:
      {
        CompileExpression(s.Value);
        if (_blockDepth > 0)
        {
          _diagnostics.Report("binding inside a block isn't supported yet", s.Span);
        }
        else
        {
          var slot = _globalCount;
          _globalCount++;
          _globals[s.Name] = new Global(slot, s.Mutable);
          _chunk.Add(OpCode.SetGlobal, s.Span, slot);
        }

        break;
      }
      case AssignStatement s:
      {
        CompileExpression(s.Value);
        if (!_globals.TryGetValue(s.Name, out var global))
        {
          _diagnostics.Report($"'{s.Name}' is not defined", s.Span);
        }
        else if (!global.Mutable)
        {
          _diagnostics.Report($"'{s.Name}' is not mutable", s.Span);
        }
        else
        {
          _chunk.Add(OpCode.SetGlobal, s.Span, global.Slot);
        }

        break;
      }
      case WhileStatement s:
        CompileWhile(s);
        break;
      default:
        _diagnostics.Report($"'{statement.GetType().Name[..^"Statement".Length]}' isn't supported yet",
          statement.Span);
        break;
    }
  }

  private void CompileExpression(Expression expression)
  {
    switch (expression)
    {
      case IntLiteralExpression e:
        EmitConstant(Value.Int(e.Value), e.Span);
        break;
      case StringLiteralExpression e:
        EmitConstant(Value.String(e.Value), e.Span);
        break;
      case BoolLiteralExpression e:
        EmitConstant(Value.Bool(e.Value), e.Span);
        break;
      case ParenthesizedExpression e:
        // ReSharper disable once TailRecursiveCall
        CompileExpression(e.Inner);
        break;
      case UnaryExpression e:
        CompileExpression(e.Operand);
        _chunk.Add(ToOpCode(e.Operator), e.Span);
        break;
      case BinaryExpression e:
        if (e.Operator is BinaryOperator.And or BinaryOperator.Or)
        {
          CompileAndOr(e);
        }
        else
        {
          CompileExpression(e.Left);
          CompileExpression(e.Right);
          _chunk.Add(ToOpCode(e.Operator), e.Span);
        }

        break;
      case BlockExpression e:
        CompileBlock(e);
        break;
      case IfExpression e:
        CompileIf(e);
        break;
      case CallExpression { Callee: NameExpression { Name: "print" }, Arguments.Count: 1 } e:
        CompileExpression(e.Arguments[0]);
        _chunk.Add(OpCode.Print, e.Span);
        break;
      case NameExpression e:
      {
        if (!_globals.TryGetValue(e.Name, out var global))
        {
          _diagnostics.Report($"'{e.Name}' is not defined", e.Span);
        }
        else
        {
          _chunk.Add(OpCode.GetGlobal, e.Span, global.Slot);
        }

        break;
      }

      default:
        _diagnostics.Report($"'{expression.GetType().Name[..^"Expression".Length]}' isn't supported yet",
          expression.Span);
        break;
    }
  }

  private void CompileAndOr(BinaryExpression e)
  {
    var isAnd = e.Operator == BinaryOperator.And;
    CompileExpression(e.Left);
    var toElse = _chunk.Add(OpCode.JumpIfFalse, e.Left.Span);
    if (isAnd)
    {
      CompileExpression(e.Right);
    }
    else
    {
      EmitConstant(Value.Bool(true), e.Span);
    }

    var toEnd = _chunk.Add(OpCode.Jump, e.Span);
    _chunk.Patch(toElse, _chunk.Count);
    if (isAnd)
    {
      EmitConstant(Value.Bool(false), e.Span);
    }
    else
    {
      CompileExpression(e.Right);
    }

    _chunk.Patch(toEnd, _chunk.Count);
  }

  private void CompileWhile(WhileStatement s)
  {
    var start = _chunk.Count;
    CompileExpression(s.Condition);
    var toEnd = _chunk.Add(OpCode.JumpIfFalse, s.Condition.Span);
    CompileBlock(s.Body);
    _chunk.Add(OpCode.Pop, s.Body.Span);
    _chunk.Add(OpCode.Jump, s.Body.Span, start);
    _chunk.Patch(toEnd, _chunk.Count);
  }

  private void CompileIf(IfExpression e)
  {
    CompileExpression(e.Condition);
    var toElse = _chunk.Add(OpCode.JumpIfFalse, e.Condition.Span);
    CompileBlock(e.Then);
    var toEnd = _chunk.Add(OpCode.Jump, e.Then.Span);
    _chunk.Patch(toElse, _chunk.Count);
    if (e.Else is not null)
    {
      CompileExpression(e.Else);
    }
    else
    {
      EmitConstant(Value.None, e.Span);
    }

    _chunk.Patch(toEnd, _chunk.Count);
  }

  private void CompileBlock(BlockExpression block)
  {
    _blockDepth++;
    // Compile all statements except the last one, which is treated as an expression if it's an expression statement.
    for (var i = 0; i < block.Statements.Count - 1; i++)
    {
      CompileStatement(block.Statements[i]);
    }

    var lastStatement = block.Statements.Count == 0 ? null : block.Statements[^1];
    if (lastStatement is ExpressionStatement e)
    {
      CompileExpression(e.Expression);
    }
    else if (lastStatement is not null)
    {
      CompileStatement(lastStatement);
      EmitConstant(Value.None, lastStatement.Span);
    }
    else
    {
      // If the block is empty, push None onto the stack.
      EmitConstant(Value.None, block.Span);
    }

    _blockDepth--;
  }

  private static OpCode ToOpCode(UnaryOperator op)
  {
    return op switch
    {
      UnaryOperator.Negate => OpCode.Negate,
      UnaryOperator.Not => OpCode.Not,
      _ => throw new UnreachableException($"unhandled unary operator: '{op.Symbol()}'"),
    };
  }

  private static OpCode ToOpCode(BinaryOperator op)
  {
    return op switch
    {
      BinaryOperator.Add => OpCode.Add,
      BinaryOperator.Subtract => OpCode.Subtract,
      BinaryOperator.Multiply => OpCode.Multiply,
      BinaryOperator.Divide => OpCode.Divide,
      BinaryOperator.Equal => OpCode.Equal,
      BinaryOperator.NotEqual => OpCode.NotEqual,
      BinaryOperator.Greater => OpCode.Greater,
      BinaryOperator.GreaterEqual => OpCode.GreaterEqual,
      BinaryOperator.Less => OpCode.Less,
      BinaryOperator.LessEqual => OpCode.LessEqual,
      BinaryOperator.Concat => OpCode.Concat,
      BinaryOperator.Remainder => OpCode.Remainder,
      BinaryOperator.And => throw new UnreachableException($"unhandled binary operator: '{op.Symbol()}'"),
      BinaryOperator.Or => throw new UnreachableException($"unhandled binary operator: '{op.Symbol()}'"),
      _ => throw new UnreachableException($"unhandled binary operator: '{op.Symbol()}'"),
    };
  }

  private void EmitConstant(Value value, Span span)
  {
    var index = _chunk.AddConstant(value);
    _chunk.Add(OpCode.Constant, span, index);
  }
}
