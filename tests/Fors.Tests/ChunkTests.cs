using System.Diagnostics;
using System.Globalization;
using Fors.Bytecode;
using Fors.Runtime;

namespace Fors.Tests;

public class ChunkTests
{
  private static Span SpanAt(int index) => new(new Position(index, 1, index + 1), new Position(index + 1, 1, index + 2));

  [Fact]
  public void NewChunk_IsEmpty()
  {
    var chunk = new Chunk();

    Assert.Empty(chunk.Instructions);
    Assert.Empty(chunk.Constants);
    Assert.Empty(chunk.Spans);
  }

  [Fact]
  public void Add_ReturnsConsecutiveIndices()
  {
    var chunk = new Chunk();

    Assert.Equal(0, chunk.Add(OpCode.Constant, SpanAt(0)));
    Assert.Equal(1, chunk.Add(OpCode.Constant, SpanAt(1)));
    Assert.Equal(2, chunk.Add(OpCode.Add, SpanAt(2)));
  }

  [Fact]
  public void Add_StoresTheInstructionWithItsOperand()
  {
    var chunk = new Chunk();

    var index = chunk.Add(OpCode.Constant, SpanAt(0), 3);

    Assert.Equal(new Instruction(OpCode.Constant, 3), chunk.Instructions[index]);
  }

  [Fact]
  public void Add_WithoutAnOperand_UsesZero()
  {
    var chunk = new Chunk();

    var index = chunk.Add(OpCode.Negate, SpanAt(0));

    Assert.Equal(0, chunk.Instructions[index].Operand);
  }

  // The VM finds the span of a failing instruction by its index, so the two
  // lists must always line up.
  [Fact]
  public void EachInstruction_KeepsItsOwnSpan()
  {
    var chunk = new Chunk();
    Span[] spans = [SpanAt(0), SpanAt(4), SpanAt(2)];

    var first = chunk.Add(OpCode.Constant, spans[0]);
    var second = chunk.Add(OpCode.Constant, spans[1]);
    var third = chunk.Add(OpCode.Multiply, spans[2]);

    Assert.Equal(chunk.Instructions.Count, chunk.Spans.Count);
    Assert.Equal(spans[0], chunk.Spans[first]);
    Assert.Equal(spans[1], chunk.Spans[second]);
    Assert.Equal(spans[2], chunk.Spans[third]);
  }

  [Fact]
  public void AddConstant_ReturnsConsecutiveIndices()
  {
    var chunk = new Chunk();

    Assert.Equal(0, chunk.AddConstant(Value.Int(5)));
    Assert.Equal(1, chunk.AddConstant(Value.String("a")));
    Assert.Equal(2, chunk.AddConstant(Value.Bool(true)));
  }

  [Fact]
  public void AddConstant_StoresTheValueAtItsIndex()
  {
    var chunk = new Chunk();

    var index = chunk.AddConstant(Value.String("Fizz"));

    Assert.Equal(Value.String("Fizz"), chunk.Constants[index]);
  }

  // Equal constants are not shared yet; each gets its own slot.
  [Fact]
  public void SameConstantTwice_GetsTwoSlots()
  {
    var chunk = new Chunk();

    var first = chunk.AddConstant(Value.Int(5));
    var second = chunk.AddConstant(Value.Int(5));

    Assert.NotEqual(first, second);
    Assert.Equal(2, chunk.Constants.Count);
  }

  [Fact]
  public void ConstantsAndInstructions_AreCountedSeparately()
  {
    var chunk = new Chunk();

    var constant = chunk.AddConstant(Value.Int(1));
    var instruction = chunk.Add(OpCode.Constant, SpanAt(0), constant);

    Assert.Equal(0, constant);
    Assert.Equal(0, instruction);
    Assert.Single(chunk.Constants);
    Assert.Single(chunk.Instructions);
  }

  [Fact]
  public void Count_IsTheIndexOfTheNextInstruction()
  {
    var chunk = new Chunk();
    Assert.Equal(0, chunk.Count);

    chunk.Add(OpCode.Constant, SpanAt(0));
    chunk.Add(OpCode.Constant, SpanAt(1));
    Assert.Equal(2, chunk.Count);

    Assert.Equal(chunk.Count, chunk.Add(OpCode.Add, SpanAt(2)));
  }

  [Fact]
  public void Count_IgnoresConstants()
  {
    var chunk = new Chunk();

    chunk.AddConstant(Value.Int(1));
    chunk.AddConstant(Value.Int(2));

    Assert.Equal(0, chunk.Count);
  }

  // OpCode is internal, so theories pass opcodes by name, as in ValueTests.
  [Theory]
  [InlineData(nameof(OpCode.Jump))]
  [InlineData(nameof(OpCode.JumpIfFalse))]
  [InlineData(nameof(OpCode.ForNext))]
  public void Patch_SetsTheJumpTarget(string op)
  {
    var chunk = new Chunk();
    var jump = chunk.Add(Enum.Parse<OpCode>(op), SpanAt(0));
    chunk.Add(OpCode.Constant, SpanAt(1));
    chunk.Add(OpCode.Pop, SpanAt(2));

    chunk.Patch(jump, 2);

    Assert.Equal(new Instruction(Enum.Parse<OpCode>(op), 2), chunk.Instructions[jump]);
  }

  // A backward jump, as at the end of a while loop.
  [Fact]
  public void Patch_CanTargetAnEarlierInstruction()
  {
    var chunk = new Chunk();
    chunk.Add(OpCode.Constant, SpanAt(0));
    chunk.Add(OpCode.Pop, SpanAt(1));
    var jump = chunk.Add(OpCode.Jump, SpanAt(2));

    chunk.Patch(jump, 0);

    Assert.Equal(0, chunk.Instructions[jump].Operand);
  }

  // Count is one past the last instruction: a jump there ends the program,
  // as an if on the last line does.
  [Fact]
  public void Patch_CanTargetTheEnd()
  {
    var chunk = new Chunk();
    var jump = chunk.Add(OpCode.JumpIfFalse, SpanAt(0));
    chunk.Add(OpCode.Constant, SpanAt(1));

    chunk.Patch(jump, chunk.Count);

    Assert.Equal(2, chunk.Instructions[jump].Operand);
  }

  [Fact]
  public void Patch_ChangesOnlyThePatchedInstruction()
  {
    var chunk = new Chunk();
    chunk.Add(OpCode.Constant, SpanAt(0), 7);
    var jump = chunk.Add(OpCode.Jump, SpanAt(1));
    chunk.Add(OpCode.Constant, SpanAt(2), 8);

    chunk.Patch(jump, 3);

    Assert.Equal(new Instruction(OpCode.Constant, 7), chunk.Instructions[0]);
    Assert.Equal(new Instruction(OpCode.Constant, 8), chunk.Instructions[2]);
    Assert.Equal(3, chunk.Count);
  }

  [Fact]
  public void Patch_KeepsTheSpan()
  {
    var chunk = new Chunk();
    var jump = chunk.Add(OpCode.Jump, SpanAt(4));

    chunk.Patch(jump, 1);

    Assert.Equal(SpanAt(4), chunk.Spans[jump]);
  }

  // Patching twice is not something the compiler does, but the last
  // target wins rather than anything adding up.
  [Fact]
  public void Patch_Twice_KeepsTheLastTarget()
  {
    var chunk = new Chunk();
    var jump = chunk.Add(OpCode.Jump, SpanAt(0));

    chunk.Patch(jump, 0);
    chunk.Patch(jump, 1);

    Assert.Equal(1, chunk.Instructions[jump].Operand);
  }

  [Theory]
  [InlineData(-1)]
  [InlineData(3)]
  [InlineData(int.MaxValue)]
  [InlineData(int.MinValue)]
  public void Patch_WithATargetOutsideTheChunk_Throws(int target)
  {
    var chunk = new Chunk();
    var jump = chunk.Add(OpCode.Jump, SpanAt(0));
    chunk.Add(OpCode.Constant, SpanAt(1));

    var error = Assert.Throws<UnreachableException>(() => chunk.Patch(jump, target));

    Assert.Contains(target.ToString(CultureInfo.InvariantCulture), error.Message);
    Assert.Equal(0, chunk.Instructions[jump].Operand);
  }

  // Patching anything but a jump is a compiler bug; it would otherwise
  // silently change a constant index or a global slot.
  [Theory]
  [InlineData(nameof(OpCode.Constant))]
  [InlineData(nameof(OpCode.GetGlobal))]
  [InlineData(nameof(OpCode.SetGlobal))]
  [InlineData(nameof(OpCode.Pop))]
  public void Patch_OnAnInstructionThatIsNotAJump_Throws(string op)
  {
    var chunk = new Chunk();
    var index = chunk.Add(Enum.Parse<OpCode>(op), SpanAt(0), 5);

    var error = Assert.Throws<UnreachableException>(() => chunk.Patch(index, 0));

    Assert.Contains(op, error.Message);
    Assert.Equal(5, chunk.Instructions[index].Operand);
  }

  // A bad index is caught by the list itself.
  [Fact]
  public void Patch_WithAnIndexOutsideTheChunk_Throws()
  {
    var chunk = new Chunk();
    chunk.Add(OpCode.Jump, SpanAt(0));

    Assert.Throws<ArgumentOutOfRangeException>(() => chunk.Patch(1, 0));
    Assert.Throws<ArgumentOutOfRangeException>(() => chunk.Patch(-1, 0));
  }
}
