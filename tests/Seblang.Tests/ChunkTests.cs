using Seblang.Bytecode;
using Seblang.Runtime;

namespace Seblang.Tests;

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
}
