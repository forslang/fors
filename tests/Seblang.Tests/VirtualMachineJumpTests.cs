using System.Diagnostics;
using Seblang.Bytecode;
using Seblang.Runtime;

namespace Seblang.Tests;

// The compiler doesn't emit jumps yet, so these chunks are built by hand and
// run on the VM directly. Once if, while, && and || compile, their tests go
// through Pipeline.Run in VirtualMachineTests.
public class VirtualMachineJumpTests
{
  private static Span At(int line, int column) =>
    new(new Position(column - 1, line, column), new Position(column, line, column + 1));

  private static (string Output, Diagnostic? Error) Run(Chunk chunk)
  {
    var output = new StringWriter { NewLine = "\n" };
    var error = new VirtualMachine(chunk, output).Run();
    return (output.ToString(), error);
  }

  private static void Constant(Chunk chunk, Value value) =>
    chunk.Add(OpCode.Constant, At(1, 1), chunk.AddConstant(value));

  // Prints a value as a statement: the value, Print, and Pop for the none
  // that Print leaves.
  private static void PrintStatement(Chunk chunk, Value value)
  {
    Constant(chunk, value);
    chunk.Add(OpCode.Print, At(1, 1));
    chunk.Add(OpCode.Pop, At(1, 1));
  }

  [Fact]
  public void Jump_SkipsTheInstructionsInBetween()
  {
    var chunk = new Chunk();
    PrintStatement(chunk, Value.String("before"));
    var jump = chunk.Add(OpCode.Jump, At(1, 1));
    PrintStatement(chunk, Value.String("skipped"));
    chunk.Patch(jump, chunk.Count);
    PrintStatement(chunk, Value.String("after"));

    Assert.Equal(("before\nafter\n", null), Run(chunk));
  }

  [Theory]
  [InlineData(true, "then\nafter\n")]
  [InlineData(false, "after\n")]
  public void JumpIfFalse_JumpsOnlyWhenTheConditionIsFalse(bool condition, string expected)
  {
    var chunk = new Chunk();
    Constant(chunk, Value.Bool(condition));
    var jump = chunk.Add(OpCode.JumpIfFalse, At(1, 1));
    PrintStatement(chunk, Value.String("then"));
    chunk.Patch(jump, chunk.Count);
    PrintStatement(chunk, Value.String("after"));

    Assert.Equal((expected, null), Run(chunk));
  }

  // 3 -> mut n, then while n > 0 { n >> print; n - 1 => n }, by hand.
  [Fact]
  public void BackwardJump_RunsALoop()
  {
    var chunk = new Chunk { GlobalCount = 1 };
    Constant(chunk, Value.Int(3));
    chunk.Add(OpCode.SetGlobal, At(1, 1), 0);
    var start = chunk.Count;
    chunk.Add(OpCode.GetGlobal, At(1, 1), 0);
    Constant(chunk, Value.Int(0));
    chunk.Add(OpCode.Greater, At(1, 1));
    var exit = chunk.Add(OpCode.JumpIfFalse, At(1, 1));
    chunk.Add(OpCode.GetGlobal, At(1, 1), 0);
    chunk.Add(OpCode.Print, At(1, 1));
    chunk.Add(OpCode.Pop, At(1, 1));
    chunk.Add(OpCode.GetGlobal, At(1, 1), 0);
    Constant(chunk, Value.Int(1));
    chunk.Add(OpCode.Subtract, At(1, 1));
    chunk.Add(OpCode.SetGlobal, At(1, 1), 0);
    chunk.Add(OpCode.Jump, At(1, 1), start);
    chunk.Patch(exit, chunk.Count);

    Assert.Equal(("3\n2\n1\n", null), Run(chunk));
  }

  // JumpIfFalse pops its condition whether it jumps or not. If a true
  // condition stayed on the stack, this loop would overflow the 256 slots
  // long before it ends.
  [Fact]
  public void LoopOfManyRounds_DoesNotGrowTheStack()
  {
    var chunk = new Chunk { GlobalCount = 1 };
    Constant(chunk, Value.Int(1000));
    chunk.Add(OpCode.SetGlobal, At(1, 1), 0);
    var start = chunk.Count;
    chunk.Add(OpCode.GetGlobal, At(1, 1), 0);
    Constant(chunk, Value.Int(0));
    chunk.Add(OpCode.Greater, At(1, 1));
    var exit = chunk.Add(OpCode.JumpIfFalse, At(1, 1));
    chunk.Add(OpCode.GetGlobal, At(1, 1), 0);
    Constant(chunk, Value.Int(1));
    chunk.Add(OpCode.Subtract, At(1, 1));
    chunk.Add(OpCode.SetGlobal, At(1, 1), 0);
    chunk.Add(OpCode.Jump, At(1, 1), start);
    chunk.Patch(exit, chunk.Count);
    chunk.Add(OpCode.GetGlobal, At(1, 1), 0);
    chunk.Add(OpCode.Print, At(1, 1));
    chunk.Add(OpCode.Pop, At(1, 1));

    Assert.Equal(("0\n", null), Run(chunk));
  }

  // A jump to Count ends the program, as an if on the last line does.
  [Fact]
  public void JumpToTheEnd_EndsTheProgram()
  {
    var chunk = new Chunk();
    var jump = chunk.Add(OpCode.Jump, At(1, 1));
    PrintStatement(chunk, Value.String("skipped"));
    chunk.Patch(jump, chunk.Count);

    Assert.Equal(("", null), Run(chunk));
  }

  [Fact]
  public void JumpedOverError_DoesNotHappen()
  {
    var chunk = new Chunk();
    var jump = chunk.Add(OpCode.Jump, At(1, 1));
    Constant(chunk, Value.Int(1));
    Constant(chunk, Value.String("a"));
    chunk.Add(OpCode.Add, At(1, 1));
    chunk.Add(OpCode.Pop, At(1, 1));
    chunk.Patch(jump, chunk.Count);
    PrintStatement(chunk, Value.String("ok"));

    Assert.Equal(("ok\n", null), Run(chunk));
  }

  // No truthiness: only a bool can be a condition. The error points at the
  // jump, which the compiler gives the span of the if or while.
  [Theory]
  [InlineData(1)]
  [InlineData(0)]
  public void JumpIfFalse_OnAnInt_IsARuntimeErrorAtTheJump(int number)
  {
    var chunk = new Chunk();
    Constant(chunk, Value.Int(number));
    chunk.Add(OpCode.JumpIfFalse, At(2, 5), 3);
    PrintStatement(chunk, Value.String("never"));

    var (output, error) = Run(chunk);

    Assert.Equal("", output);
    Assert.NotNull(error);
    Assert.Equal("expected bool, found int", error.Message);
    Assert.Equal(At(2, 5), error.Span);
  }

  [Fact]
  public void JumpIfFalse_OnNone_IsARuntimeError()
  {
    var chunk = new Chunk();
    Constant(chunk, Value.None);
    chunk.Add(OpCode.JumpIfFalse, At(1, 1), 2);

    Assert.Equal("expected bool, found none", Run(chunk).Error?.Message);
  }

  // After a jump, _ip is the instruction landed on, so an error there gets
  // its own span, not the jump's.
  [Fact]
  public void ErrorAfterAJump_PointsAtTheFailingInstruction()
  {
    var chunk = new Chunk();
    var jump = chunk.Add(OpCode.Jump, At(1, 1));
    chunk.Add(OpCode.Pop, At(2, 1));
    chunk.Patch(jump, chunk.Count);
    Constant(chunk, Value.Int(1));
    Constant(chunk, Value.String("a"));
    chunk.Add(OpCode.Add, At(5, 3));

    var error = Run(chunk).Error;

    Assert.NotNull(error);
    Assert.Equal("expected int, found string", error.Message);
    Assert.Equal(At(5, 3), error.Span);
  }

  // Popping an empty stack can only be a compiler bug, so it is not turned
  // into a diagnostic.
  [Theory]
  [InlineData(nameof(OpCode.Pop))]
  [InlineData(nameof(OpCode.JumpIfFalse))]
  [InlineData(nameof(OpCode.Print))]
  public void PopOnAnEmptyStack_IsAStackUnderflow(string op)
  {
    var chunk = new Chunk();
    chunk.Add(Enum.Parse<OpCode>(op), At(1, 1));

    var exception = Assert.Throws<UnreachableException>(() => Run(chunk));

    Assert.Equal("stack underflow", exception.Message);
  }

  // One Pop too many on a path through a jump, the kind of compiler bug the
  // check is there for.
  [Fact]
  public void ExtraPopAfterAJump_IsAStackUnderflow()
  {
    var chunk = new Chunk();
    Constant(chunk, Value.Bool(true));
    chunk.Add(OpCode.JumpIfFalse, At(1, 1), 2);
    chunk.Add(OpCode.Pop, At(1, 1));

    Assert.Throws<UnreachableException>(() => Run(chunk));
  }
}
