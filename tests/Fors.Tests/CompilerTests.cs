using Fors.Bytecode;
using Fors.Compiling;
using Fors.Runtime;

namespace Fors.Tests;

// Each instruction is shown as its opcode, a Constant also with the value
// it pushes, a global or local (and Append) with its slot, a jump with its
// target, PopUnder and MakeList with their count, MakeRange with 1 for
// inclusive and Call with its argument count, so the tests read like the
// stack machine runs:
// "Constant 1", "Constant 2", "Add", "SetGlobal 0", "JumpIfFalse 4".
// The built-ins take the first global slots, so a built-in is shown by its
// name ("GetGlobal print") and the program's own globals are numbered from
// the first slot after them; adding a built-in then changes no test.
public class CompilerTests
{
  private static readonly int BuiltinCount = Builtins.Functions.Count;

  private static (Chunk Chunk, Diagnostic[] Diagnostics) CompileWithDiagnostics(string source)
  {
    var parsed = Pipeline.Parse(source);
    Assert.Empty(parsed.Diagnostics);

    var diagnostics = new DiagnosticBag();
    var chunk = new Compiler(parsed.Program, diagnostics).Compile();
    return (chunk, [.. diagnostics]);
  }

  private static Chunk Compile(string source)
  {
    var (chunk, diagnostics) = CompileWithDiagnostics(source);
    Assert.Empty(diagnostics);
    return chunk;
  }

  // The program's own global slots, without those of the built-ins.
  private static int ProgramGlobals(Chunk chunk) => chunk.GlobalCount - BuiltinCount;

  private static string[] Code(string source)
  {
    var chunk = Compile(source);
    return [.. chunk.Instructions.Select(i => Show(chunk, i))];
  }

  private static string Show(Chunk chunk, Instruction instruction)
  {
    switch (instruction.Op)
    {
      case OpCode.Constant:
        var value = chunk.Constants[instruction.Operand];
        return value.IsString ? $"Constant \"{value}\"" : $"Constant {value}";
      case OpCode.GetGlobal:
      case OpCode.SetGlobal:
        return instruction.Operand < BuiltinCount
          ? $"{instruction.Op} {Builtins.Functions[instruction.Operand].Name}"
          : $"{instruction.Op} {instruction.Operand - BuiltinCount}";
      case OpCode.GetLocal:
      case OpCode.SetLocal:
      case OpCode.Jump:
      case OpCode.JumpIfFalse:
      case OpCode.PopUnder:
      case OpCode.MakeList:
      case OpCode.MakeRange:
      case OpCode.Append:
      case OpCode.Call:
        return $"{instruction.Op} {instruction.Operand}";
      default:
        return instruction.Op.ToString();
    }
  }

  private static Diagnostic CompileError(string source) =>
    Assert.Single(CompileWithDiagnostics(source).Diagnostics);

  private static string Covered(string source, Span span) => source[span.Start.Index..span.End.Index];

  [Fact]
  public void EmptyProgram_GivesAnEmptyChunk()
  {
    Assert.Empty(Code(""));
  }

  [Theory]
  [InlineData("5", "Constant 5")]
  [InlineData("0", "Constant 0")]
  [InlineData("\"Fizz\"", "Constant \"Fizz\"")]
  [InlineData("\"\"", "Constant \"\"")]
  [InlineData("true", "Constant true")]
  [InlineData("false", "Constant false")]
  [InlineData("none", "Constant none")]
  public void Literal_PushesItsValueAndTheStatementPopsIt(string source, string constant)
  {
    Assert.Equal([constant, "Pop"], Code(source));
  }

  [Fact]
  public void Literal_StoresItsValueInTheConstantPool()
  {
    var chunk = Compile("7");

    Assert.Equal(Runtime.Value.Int(7), Assert.Single(chunk.Constants));
    Assert.Equal(0, chunk.Instructions[0].Operand);
  }

  [Theory]
  [InlineData("-5", "Negate")]
  [InlineData("!true", "Not")]
  public void Unary_CompilesItsOperandFirst(string source, string op)
  {
    Assert.Equal(3, Code(source).Length);
    Assert.Equal(op, Code(source)[1]);
  }

  // Left before right: the VM pops the right operand first, so swapping
  // them would turn 10 - 4 into 4 - 10.
  [Theory]
  [InlineData("10 - 4", "Subtract")]
  [InlineData("10 / 4", "Divide")]
  [InlineData("10 % 4", "Remainder")]
  public void Binary_CompilesLeftThenRightThenTheOperator(string source, string op)
  {
    Assert.Equal(["Constant 10", "Constant 4", op, "Pop"], Code(source));
  }

  [Theory]
  [InlineData("1 + 2", "Add")]
  [InlineData("1 - 2", "Subtract")]
  [InlineData("1 * 2", "Multiply")]
  [InlineData("1 / 2", "Divide")]
  [InlineData("1 % 2", "Remainder")]
  [InlineData("1 ++ 2", "Concat")]
  [InlineData("1 == 2", "Equal")]
  [InlineData("1 != 2", "NotEqual")]
  [InlineData("1 < 2", "Less")]
  [InlineData("1 > 2", "Greater")]
  [InlineData("1 <= 2", "LessEqual")]
  [InlineData("1 >= 2", "GreaterEqual")]
  public void EachBinaryOperator_HasItsOwnOpcode(string source, string op)
  {
    Assert.Equal(["Constant 1", "Constant 2", op, "Pop"], Code(source));
  }

  // The tree already has the precedence, so the instructions come out in
  // postfix order: operands first, the operator last.
  [Fact]
  public void NestedExpression_FollowsTheTree()
  {
    Assert.Equal(
      ["Constant 1", "Constant 2", "Constant 3", "Multiply", "Add", "Pop"],
      Code("1 + 2 * 3"));
  }

  [Fact]
  public void Parentheses_AddNoInstructionOfTheirOwn()
  {
    Assert.Equal(
      ["Constant 1", "Constant 2", "Add", "Constant 3", "Multiply", "Pop"],
      Code("(1 + 2) * 3"));
  }

  [Fact]
  public void NestedParentheses_AreSeeThrough()
  {
    Assert.Equal(["Constant 5", "Pop"], Code("((5))"));
  }

  [Fact]
  public void MinusOfParenthesized_NegatesTheWholeGroup()
  {
    Assert.Equal(["Constant 1", "Constant 2", "Add", "Negate", "Pop"], Code("-(1 + 2)"));
  }

  // print is an ordinary call to a built-in: the function from its global,
  // the argument, then Call.
  [Theory]
  [InlineData("print(1 + 2 * 3)")]
  [InlineData("1 + 2 * 3 >> print")]
  public void Print_IsACallToTheBuiltin(string source)
  {
    Assert.Equal(
      ["GetGlobal print", "Constant 1", "Constant 2", "Constant 3", "Multiply", "Add", "Call 1", "Pop"],
      Code(source));
  }

  [Fact]
  public void PrintOfConcat_PrintsTheJoinedString()
  {
    Assert.Equal(
      ["GetGlobal print", "Constant \"a\"", "Constant \"b\"", "Concat", "Call 1", "Pop"],
      Code("\"a\" ++ \"b\" >> print"));
  }

  [Fact]
  public void EachStatement_EndsWithPop()
  {
    Assert.Equal(
      ["GetGlobal print", "Constant 1", "Call 1", "Pop", "Constant 2", "Pop"],
      Code("1 >> print\n2"));
  }

  // No Print opcode is left: a call with any number of arguments compiles
  // the same way, and the VM checks the count.
  [Theory]
  [InlineData("print()", 0)]
  [InlineData("print(1, 2)", 2)]
  public void PrintWithTheWrongNumberOfArguments_StillCompilesAsACall(string source, int count)
  {
    Assert.Equal($"Call {count}", Code(source)[^2]);
  }

  [Fact]
  public void EachInstruction_HasASpan()
  {
    var chunk = Compile("1 + 2 >> print\n3");

    Assert.Equal(chunk.Instructions.Count, chunk.Spans.Count);
  }

  // Each instruction points at the node it came from, so a runtime error in
  // an operator can underline the whole operation.
  [Fact]
  public void Spans_CoverTheNodeEachInstructionCameFrom()
  {
    const string source = "1 + 2 * 3 >> print";
    var chunk = Compile(source);

    string[] covered = [.. chunk.Spans.Select(s => source[s.Start.Index..s.End.Index])];

    Assert.Equal(
      ["print", "1", "2", "3", "2 * 3", "1 + 2 * 3", "1 + 2 * 3 >> print", "1 + 2 * 3 >> print"],
      covered);
  }

  [Theory]
  [InlineData("1 -> x\nx.y", "'Field'")]
  public void UnsupportedNode_IsReportedByName(string source, string expectedInMessage)
  {
    var error = CompileError(source);

    Assert.Contains(expectedInMessage, error.Message);
    Assert.Contains("not supported yet", error.Message.Replace("isn't", "is not"));
  }

  [Fact]
  public void UnsupportedNode_IsReportedWhereItStands()
  {
    var error = CompileError("1 -> x\n1 + x.y");

    Assert.Equal((2, 5), (error.Span.Start.Line, error.Span.Start.Column));
  }

  // A bind is a statement: SetGlobal takes the value off the stack, so
  // there is no Pop after it.
  [Fact]
  public void Bind_StoresTheValueInANewSlot()
  {
    Assert.Equal(["Constant 5", "SetGlobal 0"], Code("5 -> x"));
  }

  [Fact]
  public void Name_PushesItsSlot()
  {
    Assert.Equal(["Constant 5", "SetGlobal 0", "GetGlobal 0", "Pop"], Code("5 -> x\nx"));
  }

  [Fact]
  public void EachBind_GetsTheNextSlot()
  {
    Assert.Equal(
      ["Constant 1", "SetGlobal 0", "Constant 2", "SetGlobal 1", "GetGlobal 0", "GetGlobal 1", "Add", "Pop"],
      Code("1 -> a\n2 -> b\na + b"));
  }

  // Binding a name again shadows it with a new slot rather than overwriting
  // the old one; later uses see the new slot.
  [Fact]
  public void RebindingAName_ShadowsItWithANewSlot()
  {
    Assert.Equal(
      ["Constant 1", "SetGlobal 0", "Constant 2", "SetGlobal 1", "GetGlobal 1", "Pop"],
      Code("1 -> x\n2 -> x\nx"));
  }

  // The value is compiled before the name is bound, so it still sees the
  // old x.
  [Fact]
  public void RebindingWithTheOldValue_ReadsTheOldSlot()
  {
    Assert.Equal(
      ["Constant 1", "SetGlobal 0", "GetGlobal 0", "Constant 1", "Add", "SetGlobal 1"],
      Code("1 -> x\nx + 1 -> x"));
  }

  [Fact]
  public void Assign_WritesTheExistingSlot()
  {
    Assert.Equal(
      ["Constant 0", "SetGlobal 0", "GetGlobal 0", "Constant 1", "Add", "SetGlobal 0"],
      Code("0 -> mut count\ncount + 1 => count"));
  }

  [Theory]
  [InlineData("", 0)]
  [InlineData("1 -> a", 1)]
  [InlineData("1 -> a\n2 -> b\n3 -> c", 3)]
  [InlineData("1 -> x\n2 -> x", 2)]
  [InlineData("0 -> mut x\n1 => x\n2 => x", 1)]
  public void GlobalCount_IsTheNumberOfSlotsHandedOut(string source, int count)
  {
    Assert.Equal(count, ProgramGlobals(Compile(source)));
  }

  [Theory]
  [InlineData("x", "'x' is not defined")]
  [InlineData("x >> print\n1 -> x", "'x' is not defined")]
  [InlineData("1 => x", "'x' is not defined")]
  [InlineData("1 -> x\n2 => x", "'x' is not mutable")]
  [InlineData("1 -> mut x\n2 -> x\n3 => x", "'x' is not mutable")]
  public void NameErrors_AreCompileErrors(string source, string message)
  {
    Assert.Equal(message, CompileError(source).Message);
  }

  [Fact]
  public void UndefinedName_IsReportedWhereItIsUsed()
  {
    var error = CompileError("1 -> a\n2 + b");

    Assert.Equal((2, 5), (error.Span.Start.Line, error.Span.Start.Column));
  }

  // A block is an expression: everything but its last statement runs as a
  // statement, and the last expression's value is left as the block's.
  [Theory]
  [InlineData("{ 5 }", new[] { "Constant 5", "Pop" })]
  [InlineData("{ 1 + 2 }", new[] { "Constant 1", "Constant 2", "Add", "Pop" })]
  [InlineData("{ 1\n2 }", new[] { "Constant 1", "Pop", "Constant 2", "Pop" })]
  [InlineData("{ 1\n2\n3 }", new[] { "Constant 1", "Pop", "Constant 2", "Pop", "Constant 3", "Pop" })]
  [InlineData("{ { 5 } }", new[] { "Constant 5", "Pop" })]
  [InlineData("{ 1 } >> print", new[] { "GetGlobal print", "Constant 1", "Call 1", "Pop" })]
  [InlineData("{ 1 } + { 2 }", new[] { "Constant 1", "Constant 2", "Add", "Pop" })]
  public void Block_LeavesItsLastExpressionsValue(string source, string[] expected)
  {
    Assert.Equal(expected, Code(source));
  }

  [Fact]
  public void EmptyBlock_PushesNone()
  {
    Assert.Equal(["Constant none", "Pop"], Code("{}"));
  }

  [Fact]
  public void BlockEndingInAStatement_PushesNone()
  {
    Assert.Equal(
      ["Constant 0", "SetGlobal 0", "Constant 3", "SetGlobal 0", "Constant none", "Pop"],
      Code("0 -> mut x\n{ 3 => x }"));
  }

  // The none of an empty block has the block's span; the none after a
  // final statement has that statement's span.
  [Fact]
  public void NoneOfABlock_HasASpan()
  {
    const string empty = "{}";
    Assert.Equal("{}", Covered(empty, Compile(empty).Spans[0]));

    const string assign = "0 -> mut x\n{ 3 => x }";
    var chunk = Compile(assign);
    Assert.Equal("3 => x", Covered(assign, chunk.Spans[4]));
  }

  // A bind inside a block makes a local: its value stays where it was
  // computed, so the bind emits nothing, and the block's end drops it
  // beneath the block's value with PopUnder.
  [Theory]
  [InlineData("{ 1 -> y }", new[] { "Constant 1", "Constant none", "PopUnder 1", "Pop" })]
  [InlineData("{ 1 -> mut y }", new[] { "Constant 1", "Constant none", "PopUnder 1", "Pop" })]
  [InlineData("{ 1 -> a\na }", new[] { "Constant 1", "GetLocal 0", "PopUnder 1", "Pop" })]
  [InlineData(
    "{ 1 -> a\n2 -> b\na + b }",
    new[] { "Constant 1", "Constant 2", "GetLocal 0", "GetLocal 1", "Add", "PopUnder 2", "Pop" })]
  [InlineData(
    "{ 0 -> mut a\n5 => a\na }",
    new[] { "Constant 0", "Constant 5", "SetLocal 0", "GetLocal 0", "PopUnder 1", "Pop" })]
  public void BindInsideABlock_MakesALocal(string source, string[] expected)
  {
    Assert.Equal(expected, Code(source));
  }

  // The slot is the value's position on the whole stack, not the number of
  // locals so far: the 10 is already on the stack when the block starts.
  [Fact]
  public void LocalSlot_CountsTheValuesBeneathTheBlock()
  {
    Assert.Equal(
      ["Constant 10", "Constant 1", "GetLocal 1", "PopUnder 1", "Add", "Pop"],
      Code("10 + { 1 -> a\na }"));
  }

  // Rebinding in the same block makes a new slot; the value still sees the
  // old one.
  [Fact]
  public void RebindInTheSameBlock_ShadowsWithANewSlot()
  {
    Assert.Equal(
      ["Constant 1", "GetLocal 0", "Constant 1", "Add", "GetLocal 1", "PopUnder 2", "Pop"],
      Code("{ 1 -> a\na + 1 -> a\na }"));
  }

  // Each block drops only its own locals.
  [Fact]
  public void NestedBlock_ReadsTheOuterLocalAndDropsOnlyItsOwn()
  {
    Assert.Equal(
      ["Constant 1", "Constant 2", "GetLocal 0", "GetLocal 1", "Add", "PopUnder 1", "PopUnder 1", "Pop"],
      Code("{ 1 -> a\n{ 2 -> b\na + b } }"));
  }

  // After an inner block ends, the next local of the outer block gets the
  // slot after the outer block's last one.
  [Fact]
  public void LocalAfterANestedBlock_GetsTheNextSlot()
  {
    Assert.Equal(
      ["Constant 1", "Constant 2", "Constant none", "PopUnder 1", "Pop", "Constant 3", "GetLocal 1", "PopUnder 2", "Pop"],
      Code("{ 1 -> a\n{ 2 -> b }\n3 -> c\nc }"));
  }

  // Sibling blocks reuse the same slots.
  [Fact]
  public void SiblingBlocks_ReuseTheirSlots()
  {
    Assert.Equal(
      ["Constant 1", "Constant none", "PopUnder 1", "Pop", "Constant 2", "GetLocal 0", "PopUnder 1", "Pop"],
      Code("{ 1 -> a }\n{ 2 -> b\nb }"));
  }

  [Theory]
  [InlineData("{ 1 -> a }\na")]
  [InlineData("{ { 1 -> a }\na }")]
  [InlineData("if true { 1 -> a } else { a }")]
  [InlineData("while false { 1 -> a }\na")]
  public void Local_IsGoneAfterItsBlock(string source)
  {
    Assert.Equal("'a' is not defined", CompileError(source).Message);
  }

  [Fact]
  public void BindInsideABlock_CreatesNoGlobal()
  {
    Assert.Equal(0, ProgramGlobals(Compile("{ 1 -> y }")));
  }

  [Fact]
  public void Local_ShadowsAGlobalUntilTheBlockEnds()
  {
    Assert.Equal(
      ["Constant 1", "SetGlobal 0", "Constant 2", "GetLocal 0", "PopUnder 1", "Pop", "GetGlobal 0", "Pop"],
      Code("1 -> x\n{ 2 -> x\nx }\nx"));
  }

  [Theory]
  [InlineData("{ 1 -> a\n2 => a }")]
  [InlineData("{ 1 -> mut a\n{ 2 -> a\n3 => a } }")]
  [InlineData("0 -> mut a\n{ 1 -> a\n2 => a }")]
  public void AssignToAnImmutableLocal_IsAnError(string source)
  {
    Assert.Equal("'a' is not mutable", CompileError(source).Message);
  }

  [Fact]
  public void AssignToAnOuterLocal_WritesItsSlot()
  {
    Assert.Equal(
      ["Constant 0", "Constant 1", "SetLocal 0", "Constant none", "PopUnder 1", "Pop"],
      Code("{ 0 -> mut a\n{ 1 => a } }"));
  }

  [Fact]
  public void PopUnder_HasTheBlocksSpan()
  {
    const string source = "{ 1 -> a\na }";
    var chunk = Compile(source);

    Assert.Equal(source, Covered(source, chunk.Spans[2]));
  }

  // The value is still compiled, so errors inside it show up.
  [Fact]
  public void BindInsideABlock_StillReportsErrorsInTheValue()
  {
    Assert.Equal("'z' is not defined", CompileError("{ z -> y }").Message);
  }

  // The block depth goes back down when a block ends, so binds after it
  // are top-level binds again.
  [Theory]
  [InlineData("{ 1 }\n2 -> y")]
  [InlineData("{ { 1 } }\n2 -> y")]
  [InlineData("{}\n{}\n2 -> y")]
  public void BindAfterABlock_IsAGlobalAgain(string source)
  {
    Assert.Equal(1, ProgramGlobals(Compile(source)));
  }

  // Assigning an existing global needs no new slot, so it is allowed in a
  // block.
  [Fact]
  public void AssignInsideABlock_WritesTheGlobal()
  {
    Assert.Equal(
      ["Constant 0", "SetGlobal 0", "Constant 1", "SetGlobal 0", "Constant none", "Pop"],
      Code("0 -> mut x\n{ 1 => x }"));
  }

  // condition, JumpIfFalse to the else part, then-block, Jump over the
  // else part, else part.
  [Fact]
  public void IfElse_JumpsOverTheBranchNotTaken()
  {
    Assert.Equal(
      ["Constant true", "JumpIfFalse 4", "Constant 1", "Jump 5", "Constant 2", "Pop"],
      Code("if true { 1 } else { 2 }"));
  }

  // Without an else, the else part is none, so the if still leaves one
  // value.
  [Fact]
  public void IfWithoutElse_HasNoneAsItsElsePart()
  {
    Assert.Equal(
      ["Constant true", "JumpIfFalse 4", "Constant 1", "Jump 5", "Constant none", "Pop"],
      Code("if true { 1 }"));
  }

  [Fact]
  public void Condition_IsCompiledBeforeTheJump()
  {
    Assert.Equal(
      ["Constant 1", "Constant 2", "Less", "JumpIfFalse 6", "Constant 3", "Jump 7", "Constant none", "Pop"],
      Code("if 1 < 2 { 3 }"));
  }

  // An else chain is a nested if in the else part. Each JumpIfFalse goes
  // to the start of its own else part, and every Jump goes to the end of
  // the whole chain.
  [Fact]
  public void ElseChain_JumpsToTheEndOfTheWholeChain()
  {
    Assert.Equal(
      [
        "Constant false", "JumpIfFalse 4", "Constant 1", "Jump 9",
        "Constant false", "JumpIfFalse 8", "Constant 2", "Jump 9",
        "Constant 3", "Pop",
      ],
      Code("if false { 1 } else false { 2 } else { 3 }"));
  }

  [Fact]
  public void ElseChainWithoutAFinalElse_EndsInNone()
  {
    Assert.Equal(
      [
        "Constant false", "JumpIfFalse 4", "Constant 1", "Jump 9",
        "Constant false", "JumpIfFalse 8", "Constant 2", "Jump 9",
        "Constant none", "Pop",
      ],
      Code("if false { 1 } else false { 2 }"));
  }

  [Fact]
  public void If_CanBeBound()
  {
    Assert.Equal(
      ["Constant true", "JumpIfFalse 4", "Constant 1", "Jump 5", "Constant 2", "SetGlobal 0"],
      Code("if true { 1 } else { 2 } -> x"));
  }

  // The JumpIfFalse is what fails for a condition that isn't a bool, so it
  // gets the condition's span and the error underlines the condition.
  [Fact]
  public void JumpIfFalse_HasTheConditionsSpan()
  {
    const string source = "if 1 == 1 { 2 }";
    var chunk = Compile(source);
    var jump = chunk.Instructions.ToList().FindIndex(i => i.Op == OpCode.JumpIfFalse);

    Assert.Equal("1 == 1", Covered(source, chunk.Spans[jump]));
  }

  [Fact]
  public void NoneOfAMissingElse_HasTheIfsSpan()
  {
    const string source = "if true { 1 }";
    var chunk = Compile(source);

    Assert.Equal(source, Covered(source, chunk.Spans[4]));
  }

  [Fact]
  public void ErrorsInEveryBranch_AreAllReported()
  {
    var (_, diagnostics) = CompileWithDiagnostics("if a { b } else c { d } else { e }");

    Assert.Equal(
      ["'a' is not defined", "'b' is not defined", "'c' is not defined", "'d' is not defined", "'e' is not defined"],
      diagnostics.Select(d => d.Message));
  }

  // The branches are blocks, so a bind in one makes a local of that
  // branch.
  [Fact]
  public void BindInsideABranch_MakesALocal()
  {
    Assert.Equal(
      ["Constant true", "JumpIfFalse 6", "Constant 1", "GetLocal 0", "PopUnder 1", "Jump 7", "Constant 2", "Pop"],
      Code("if true { 1 -> a\na } else { 2 }"));
  }

  // The else branch starts at the height before the then-block, so its
  // local gets the same slot as the then-branch's.
  [Fact]
  public void LocalsInBothBranches_GetTheSameSlot()
  {
    Assert.Equal(
      [
        "Constant true", "JumpIfFalse 6", "Constant 1", "GetLocal 0", "PopUnder 1", "Jump 9",
        "Constant 2", "GetLocal 0", "PopUnder 1", "Pop",
      ],
      Code("if true { 1 -> a\na } else { 2 -> b\nb }"));
  }

  [Fact]
  public void BindAfterAnIf_IsAGlobalAgain()
  {
    Assert.Equal(1, ProgramGlobals(Compile("if true { 1 } else { 2 }\n3 -> y")));
  }

  // Every jump the compiler patches points inside the chunk or at its end.
  [Theory]
  [InlineData("if true { 1 }")]
  [InlineData("if true { 1 } else { 2 }")]
  [InlineData("if false { 1 } else false { 2 } else { 3 }")]
  [InlineData("if true { if false { 1 } } else { 2 }")]
  [InlineData("while false {}")]
  [InlineData("while true { if false { 1 } }")]
  [InlineData("while true { while false {} }")]
  public void JumpTargets_AreInsideTheChunk(string source)
  {
    var chunk = Compile(source);

    Assert.All(
      chunk.Instructions.Where(i => i.Op is OpCode.Jump or OpCode.JumpIfFalse),
      i => Assert.InRange(i.Operand, 0, chunk.Count));
  }

  // start: condition, JumpIfFalse out of the loop, body, Pop of the body's
  // value, Jump back to the condition. A while is a statement, so nothing
  // is left after it.
  [Fact]
  public void While_JumpsBackToItsCondition()
  {
    Assert.Equal(
      [
        "Constant 0", "SetGlobal 0",
        "GetGlobal 0", "Constant 3", "Less", "JumpIfFalse 13",
        "GetGlobal 0", "Constant 1", "Add", "SetGlobal 0", "Constant none", "Pop",
        "Jump 2",
      ],
      Code("0 -> mut i\nwhile i < 3 { i + 1 => i }"));
  }

  [Fact]
  public void EmptyWhile_StillPopsTheBodysNone()
  {
    Assert.Equal(["Constant false", "JumpIfFalse 5", "Constant none", "Pop", "Jump 0"], Code("while false {}"));
  }

  // The body is a block, so its last expression leaves a value; the loop
  // pops it every round.
  [Fact]
  public void BodysValue_IsPoppedBeforeJumpingBack()
  {
    Assert.Equal(["Constant true", "JumpIfFalse 5", "Constant 1", "Pop", "Jump 0"], Code("while true { 1 }"));
  }

  [Fact]
  public void NestedWhile_JumpsBackToItsOwnCondition()
  {
    Assert.Equal(
      [
        "Constant true", "JumpIfFalse 10",
        "Constant false", "JumpIfFalse 7", "Constant none", "Pop", "Jump 2",
        "Constant none", "Pop",
        "Jump 0",
      ],
      Code("while true { while false {} }"));
  }

  // A while ending a block is a statement, so the block's value is none.
  [Fact]
  public void WhileAtTheEndOfABlock_GivesNone()
  {
    Assert.Equal(
      ["Constant false", "JumpIfFalse 5", "Constant none", "Pop", "Jump 0", "Constant none", "Pop"],
      Code("{ while false {} }"));
  }

  [Fact]
  public void WhilesJumpIfFalse_HasTheConditionsSpan()
  {
    const string source = "while 1 == 1 {}";
    var chunk = Compile(source);
    var jump = chunk.Instructions.ToList().FindIndex(i => i.Op == OpCode.JumpIfFalse);

    Assert.Equal("1 == 1", Covered(source, chunk.Spans[jump]));
  }

  [Fact]
  public void ErrorsInConditionAndBody_AreAllReported()
  {
    var (_, diagnostics) = CompileWithDiagnostics("while a { b }");

    Assert.Equal(["'a' is not defined", "'b' is not defined"], diagnostics.Select(d => d.Message));
  }

  // The body's locals are dropped at the end of every round.
  [Fact]
  public void BindInsideAWhile_MakesALocalOfTheBody()
  {
    Assert.Equal(
      ["Constant false", "JumpIfFalse 7", "Constant 1", "Constant none", "PopUnder 1", "Pop", "Jump 0"],
      Code("while false { 1 -> a }"));
  }

  [Fact]
  public void WhileInsideABlock_UsesTheBlocksLocal()
  {
    Assert.Equal(
      [
        "Constant 0", "GetLocal 0", "Constant 3", "Less", "JumpIfFalse 12",
        "GetLocal 0", "Constant 1", "Add", "SetLocal 0", "Constant none", "Pop", "Jump 1",
        "Constant none", "PopUnder 1", "Pop",
      ],
      Code("{ 0 -> mut i\nwhile i < 3 { i + 1 => i } }"));
  }

  [Fact]
  public void BindAfterAWhile_IsAGlobalAgain()
  {
    Assert.Equal(1, ProgramGlobals(Compile("while false {}\n3 -> y")));
  }

  // a && b compiles as if a { b } else { false }: the right operand only
  // runs when the left one is true.
  [Fact]
  public void And_JumpsOverTheRightOperandWhenTheLeftIsFalse()
  {
    Assert.Equal(
      ["Constant true", "JumpIfFalse 4", "Constant false", "Jump 5", "Constant false", "Pop"],
      Code("true && false"));
  }

  // a || b compiles as if a { true } else { b }: the right operand only
  // runs when the left one is false.
  [Fact]
  public void Or_JumpsToTheRightOperandWhenTheLeftIsFalse()
  {
    Assert.Equal(
      ["Constant false", "JumpIfFalse 4", "Constant true", "Jump 5", "Constant true", "Pop"],
      Code("false || true"));
  }

  [Fact]
  public void AndOr_CompileTheirOperandsAsExpressions()
  {
    Assert.Equal(
      [
        "Constant 1", "Constant 2", "Less", "JumpIfFalse 8",
        "Constant 3", "Constant 4", "Less", "Jump 9",
        "Constant false", "Pop",
      ],
      Code("1 < 2 && 3 < 4"));
  }

  // && binds tighter than ||, so this is a || (b && c): the && is the
  // right operand of the ||, compiled in its else part.
  [Fact]
  public void AndInsideOr_IsTheRightOperand()
  {
    Assert.Equal(
      [
        "Constant false", "JumpIfFalse 4", "Constant true", "Jump 9",
        "Constant true", "JumpIfFalse 8", "Constant false", "Jump 9", "Constant false",
        "Pop",
      ],
      Code("false || true && false"));
  }

  // The JumpIfFalse fails when the left operand isn't a bool, so it gets
  // the left operand's span.
  [Theory]
  [InlineData("1 == 1 && true", "1 == 1")]
  [InlineData("1 == 1 || true", "1 == 1")]
  public void AndOrsJumpIfFalse_HasTheLeftOperandsSpan(string source, string left)
  {
    var chunk = Compile(source);
    var jump = chunk.Instructions.ToList().FindIndex(i => i.Op == OpCode.JumpIfFalse);

    Assert.Equal(left, Covered(source, chunk.Spans[jump]));
  }

  [Theory]
  [InlineData("a && b")]
  [InlineData("a || b")]
  public void ErrorsInBothOperands_AreReported(string source)
  {
    var (_, diagnostics) = CompileWithDiagnostics(source);

    Assert.Equal(["'a' is not defined", "'b' is not defined"], diagnostics.Select(d => d.Message));
  }

  [Theory]
  [InlineData("true && false")]
  [InlineData("true || false")]
  [InlineData("true && false || true && (false || true)")]
  [InlineData("if true && false { 1 } else false || true { 2 }")]
  [InlineData("while false && true {}")]
  public void AndOrJumpTargets_AreInsideTheChunk(string source)
  {
    var chunk = Compile(source);

    Assert.All(
      chunk.Instructions.Where(i => i.Op is OpCode.Jump or OpCode.JumpIfFalse),
      i => Assert.InRange(i.Operand, 0, chunk.Count));
  }

  // A compile with errors is never run, but its stack discipline still
  // holds: a failed expression leaves a placeholder none (one value, as
  // expected of an expression) and a failed statement pops the value it
  // compiled. Compile() checks the stack height after every top-level
  // statement and throws if it is off, so these must not throw.
  [Theory]
  [InlineData("x", new[] { "Constant none", "Pop" })]
  [InlineData("1 + x", new[] { "Constant 1", "Constant none", "Add", "Pop" })]
  [InlineData("1 -> x\nx.y", new[] { "Constant 1", "SetGlobal 0", "Constant none", "Pop" })]
  [InlineData("1 => x", new[] { "Constant 1", "Pop" })]
  [InlineData("1 -> x\n2 => x", new[] { "Constant 1", "SetGlobal 0", "Constant 2", "Pop" })]
  [InlineData(
    "{ 1 -> a\n2 => a }",
    new[] { "Constant 1", "Constant 2", "Pop", "Constant none", "PopUnder 1", "Pop" })]
  [InlineData("continue", new string[0])]
  [InlineData("break 5", new[] { "Constant 5", "Pop" })]
  [InlineData(
    "while true { break 5 }",
    new[] { "Constant true", "JumpIfFalse 7", "Constant 5", "Pop", "Constant none", "Pop", "Jump 0" })]
  public void FailedNode_KeepsTheStackBalanced(string source, string[] expected)
  {
    var (chunk, diagnostics) = CompileWithDiagnostics(source);

    Assert.NotEmpty(diagnostics);
    Assert.Equal(expected, chunk.Instructions.Select(i => Show(chunk, i)));
  }

  [Fact]
  public void Placeholder_HasTheFailedExpressionsSpan()
  {
    const string source = "1 + x";
    var (chunk, _) = CompileWithDiagnostics(source);

    Assert.Equal("x", Covered(source, chunk.Spans[1]));
  }

  // Errors nested inside blocks, branches, loops and && and ||, each of
  // which would leave the height off by one without the placeholder or Pop.
  [Theory]
  [InlineData("{ x }", "'x' is not defined")]
  [InlineData("{ x\n1 }", "'x' is not defined")]
  [InlineData("(x)", "'x' is not defined")]
  [InlineData("-x", "'x' is not defined")]
  [InlineData("x >> print", "'x' is not defined")]
  [InlineData("if x { 1 }", "'x' is not defined")]
  [InlineData("if true { x } else { 1 }", "'x' is not defined")]
  [InlineData("if true { 1 } else { x }", "'x' is not defined")]
  [InlineData("while x {}", "'x' is not defined")]
  [InlineData("while false { x }", "'x' is not defined")]
  [InlineData("while false { 1 => x }", "'x' is not defined")]
  [InlineData("1 -> x\nwhile false { 2 => x }", "'x' is not mutable")]
  [InlineData("x && true", "'x' is not defined")]
  [InlineData("true || x", "'x' is not defined")]
  [InlineData("1 -> x\n1 + x.y", "'Field' isn't supported yet")]
  [InlineData("1 -> x\n1 -> mut a\nx.y => a", "'Field' isn't supported yet")]
  [InlineData("{ 1 -> a\n2 => a\n3 }", "'a' is not mutable")]
  [InlineData("if true { 1 -> a\nb } else { 2 }", "'b' is not defined")]
  [InlineData("{ continue }", "'continue' must be inside a loop")]
  [InlineData("if true { break } else { 1 }", "'break' must be inside a loop")]
  [InlineData("while true { { 1 -> a\nbreak 2 } }", "a while has no value to break with")]
  public void NestedError_IsReportedWithoutUnbalancingTheStack(string source, string message)
  {
    Assert.Equal(message, CompileError(source).Message);
  }

  // Code after an error still compiles with the right height, so later
  // errors are reported too.
  [Fact]
  public void ErrorsOnSeveralLines_AreAllReported()
  {
    var (_, diagnostics) = CompileWithDiagnostics("x\n1 => y\n{ 2 -> z\n3 => z }\nif w { 3 }");

    Assert.Equal(
      ["'x' is not defined", "'y' is not defined", "'z' is not mutable", "'w' is not defined"],
      diagnostics.Select(d => d.Message));
  }

  // break jumps to the loop's end, continue back to its condition. The
  // body ends in a statement, so the dead code after the jump still pushes
  // the block's none.
  [Theory]
  [InlineData(
    "while true { break }",
    new[] { "Constant true", "JumpIfFalse 6", "Jump 6", "Constant none", "Pop", "Jump 0" })]
  [InlineData(
    "while true { continue }",
    new[] { "Constant true", "JumpIfFalse 6", "Jump 0", "Constant none", "Pop", "Jump 0" })]
  public void BreakAndContinue_JumpToTheEndAndTheStart(string source, string[] expected)
  {
    Assert.Equal(expected, Code(source));
  }

  // Every break of a loop is patched to the same end.
  [Fact]
  public void SeveralBreaks_AllJumpToTheEnd()
  {
    Assert.Equal(
      [
        "Constant true", "JumpIfFalse 13", "Constant true", "JumpIfFalse 7", "Jump 13", "Constant none",
        "Jump 8", "Constant none", "Pop", "Jump 13", "Constant none", "Pop", "Jump 0",
      ],
      Code("while true { if true { break }\nbreak }"));
  }

  // The body's locals are still on the stack at a break or continue, so
  // they are popped before the jump.
  [Fact]
  public void Break_PopsTheBodysLocals()
  {
    Assert.Equal(
      ["Constant true", "JumpIfFalse 9", "Constant 1", "Pop", "Jump 9", "Constant none", "PopUnder 1", "Pop", "Jump 0"],
      Code("while true { 1 -> a\nbreak }"));
  }

  [Fact]
  public void Continue_PopsTheLocalsOfEveryBlockInsideTheLoop()
  {
    Assert.Equal(
      [
        "Constant true", "JumpIfFalse 12", "Constant 1", "Constant 2", "Pop", "Pop", "Jump 0",
        "Constant none", "PopUnder 1", "PopUnder 1", "Pop", "Jump 0",
      ],
      Code("while true { 1 -> a\n{ 2 -> b\ncontinue } }"));
  }

  // Only what lies above the loop's height is popped: a local of the block
  // around the loop stays.
  [Fact]
  public void Break_KeepsTheLocalsOutsideTheLoop()
  {
    Assert.Equal(
      [
        "Constant 1", "Constant true", "JumpIfFalse 10", "Constant 2", "Pop", "Jump 10", "Constant none",
        "PopUnder 1", "Pop", "Jump 1", "Constant none", "PopUnder 1", "Pop",
      ],
      Code("{ 1 -> a\nwhile true { 2 -> b\nbreak } }"));
  }

  // The code after a break is dead but still compiled, with the height from
  // before the break: a is still slot 0 and the block's end drops it.
  [Fact]
  public void CodeAfterABreak_SeesTheHeightFromBeforeIt()
  {
    Assert.Equal(
      ["Constant true", "JumpIfFalse 9", "Constant 1", "Pop", "Jump 9", "GetLocal 0", "PopUnder 1", "Pop", "Jump 0"],
      Code("while true { 1 -> a\nbreak\na }"));
  }

  // A break belongs to the innermost loop.
  [Fact]
  public void BreakInANestedLoop_LeavesOnlyTheInnerLoop()
  {
    Assert.Equal(
      [
        "Constant true", "JumpIfFalse 12", "Constant true", "JumpIfFalse 8", "Jump 8", "Constant none",
        "Pop", "Jump 2", "Jump 12", "Constant none", "Pop", "Jump 0",
      ],
      Code("while true { while true { break }\nbreak }"));
  }

  [Fact]
  public void BreaksPopsAndJump_HaveTheBreaksSpan()
  {
    const string source = "while true { 1 -> a\nbreak }";
    var chunk = Compile(source);

    Assert.Equal("break", Covered(source, chunk.Spans[3]));
    Assert.Equal("break", Covered(source, chunk.Spans[4]));
  }

  [Theory]
  [InlineData("break", "'break' must be inside a loop")]
  [InlineData("continue", "'continue' must be inside a loop")]
  [InlineData("{ break }", "'break' must be inside a loop")]
  [InlineData("if true { continue }", "'continue' must be inside a loop")]
  [InlineData("while false {}\nbreak", "'break' must be inside a loop")]
  [InlineData("while false {}\n{ continue }", "'continue' must be inside a loop")]
  [InlineData("break 5", "'break' must be inside a loop")]
  [InlineData("while true { break 5 }", "a while has no value to break with")]
  [InlineData("while true { if true { break 1 + 2 } }", "a while has no value to break with")]
  public void MisplacedBreakOrContinue_IsAnError(string source, string message)
  {
    Assert.Equal(message, CompileError(source).Message);
  }

  [Fact]
  public void BreakOutsideALoop_IsReportedAtTheBreak()
  {
    const string source = "1\n{ break }";

    Assert.Equal("break", Covered(source, CompileError(source).Span));
  }

  // The value is still compiled, so errors inside it are reported too.
  [Theory]
  [InlineData("break x", "'break' must be inside a loop")]
  [InlineData("while true { break x }", "a while has no value to break with")]
  public void BreakValue_IsStillCompiled(string source, string message)
  {
    var (_, diagnostics) = CompileWithDiagnostics(source);

    Assert.Equal(["'x' is not defined", message], diagnostics.Select(d => d.Message));
  }

  // The elements are compiled in order, then MakeList collects them.
  [Theory]
  [InlineData("[1, 2, 3]", new[] { "Constant 1", "Constant 2", "Constant 3", "MakeList 3", "Pop" })]
  [InlineData("[]", new[] { "MakeList 0", "Pop" })]
  [InlineData("[\"a\"]", new[] { "Constant \"a\"", "MakeList 1", "Pop" })]
  [InlineData("[1 + 2, 3]", new[] { "Constant 1", "Constant 2", "Add", "Constant 3", "MakeList 2", "Pop" })]
  [InlineData(
    "[[1], []]",
    new[] { "Constant 1", "MakeList 1", "MakeList 0", "MakeList 2", "Pop" })]
  [InlineData(
    "{ 1 -> a\n[a, a] }",
    new[] { "Constant 1", "GetLocal 0", "GetLocal 0", "MakeList 2", "PopUnder 1", "Pop" })]
  [InlineData(
    "[1] ++ [2]",
    new[] { "Constant 1", "MakeList 1", "Constant 2", "MakeList 1", "Concat", "Pop" })]
  public void ListLiteral_CollectsItsElements(string source, string[] expected)
  {
    Assert.Equal(expected, Code(source));
  }

  [Fact]
  public void MakeList_HasTheLiteralsSpan()
  {
    const string source = "[1, 2]";
    var chunk = Compile(source);

    Assert.Equal(source, Covered(source, chunk.Spans[2]));
  }

  [Fact]
  public void ErrorsInListElements_AreAllReported()
  {
    var (_, diagnostics) = CompileWithDiagnostics("[a, 1, b]");

    Assert.Equal(["'a' is not defined", "'b' is not defined"], diagnostics.Select(d => d.Message));
  }

  // The list (slot 0), the index (slot 1) and the buffer (slot 2) sit in
  // hidden slots below the loop variable (slot 3). Each round checks the
  // index, pushes the item as n, appends the body's value, pops n and adds 1
  // to the index; at the end the buffer becomes the list and the list and
  // index are dropped from under it.
  [Fact]
  public void For_CollectsTheBodysValues()
  {
    Assert.Equal(
      [
        "Constant 1", "MakeList 1", "Constant 0", "NewBuffer",
        "GetLocal 1", "GetLocal 0", "Length", "Less", "JumpIfFalse 20",
        "GetLocal 0", "GetLocal 1", "GetItem",
        "GetLocal 3", "Append 2", "Pop",
        "GetLocal 1", "Constant 1", "Add", "SetLocal 1", "Jump 4",
        "FinishList", "PopUnder 2", "Pop",
      ],
      Code("[1] >> for n { n }"));
  }

  // The hidden slots count the values beneath the for: here the 10 is in
  // slot 0, so everything moves up by one.
  [Fact]
  public void ForInsideAnExpression_UsesTheSlotsAboveIt()
  {
    Assert.Equal(
      [
        "Constant 10", "Constant 1", "MakeList 1", "Constant 0", "NewBuffer",
        "GetLocal 2", "GetLocal 1", "Length", "Less", "JumpIfFalse 21",
        "GetLocal 1", "GetLocal 2", "GetItem",
        "GetLocal 4", "Append 3", "Pop",
        "GetLocal 2", "Constant 1", "Add", "SetLocal 2", "Jump 5",
        "FinishList", "PopUnder 2", "Add", "Pop",
      ],
      Code("10 + ([1] >> for n { n })"));
  }

  [Fact]
  public void ForInsideABlock_UsesTheSlotsAboveTheBlocksLocals()
  {
    var code = Code("{ 1 -> a\n[a] >> for n { a + n } }");

    Assert.Contains("Append 3", code);
    Assert.Contains("GetLocal 4", code);
    Assert.Equal("GetLocal 0", code[1]);
  }

  // The inner for's hidden slots and variable sit above the outer for's.
  [Fact]
  public void NestedFor_UsesItsOwnSlots()
  {
    var code = Code("[[1]] >> for xs { xs >> for x { x } }");

    Assert.Equal(
      ["Append 6", "Append 2"],
      code.Where(line => line.StartsWith("Append")));
    Assert.Equal(
      ["SetLocal 5", "SetLocal 1"],
      code.Where(line => line.StartsWith("SetLocal")));
  }

  // A continue pops n and jumps to the index increment, skipping the
  // Append. The code after it is dead but still compiled: the block's none
  // is appended and n popped as usual.
  [Fact]
  public void ContinueInAFor_JumpsToTheIncrement()
  {
    Assert.Equal(
      [
        "Constant 1", "MakeList 1", "Constant 0", "NewBuffer",
        "GetLocal 1", "GetLocal 0", "Length", "Less", "JumpIfFalse 22",
        "GetLocal 0", "GetLocal 1", "GetItem",
        "Pop", "Jump 17",
        "Constant none", "Append 2", "Pop",
        "GetLocal 1", "Constant 1", "Add", "SetLocal 1", "Jump 4",
        "FinishList", "PopUnder 2", "Pop",
      ],
      Code("[1] >> for n { continue }"));
  }

  // A break pops n and jumps to FinishList, so the result is what has been
  // collected so far.
  [Fact]
  public void BreakInAFor_JumpsToFinishList()
  {
    var code = Code("[1] >> for n { break }");

    Assert.Equal(["Pop", "Jump 22"], code[12..14]);
    Assert.Equal("FinishList", code[22]);
  }

  // break x appends x first, then pops n and leaves like a plain break.
  [Fact]
  public void BreakWithAValueInAFor_AppendsItThenBreaks()
  {
    var code = Code("[1] >> for n { break n }");

    Assert.Equal(["GetLocal 3", "Append 2", "Pop", "Jump 24"], code[12..16]);
    Assert.Equal("FinishList", code[24]);
  }

  // The body's locals are above the loop's level too, so they are popped
  // along with n before the jump.
  [Fact]
  public void ContinueInAFor_PopsTheBodysLocalsAndTheVariable()
  {
    var code = Code("[1] >> for n { 1 -> a\ncontinue }");

    Assert.Equal(["Constant 1", "Pop", "Pop", "Jump 20"], code[12..16]);
    Assert.Equal("GetLocal 1", code[20]);
  }

  // break and continue belong to the innermost loop, whichever kind it is.
  [Fact]
  public void BreakInAWhileInsideAFor_LeavesOnlyTheWhile()
  {
    Assert.Empty(CompileWithDiagnostics("[1] >> for n { while true { break } }").Diagnostics);
    Assert.Equal(
      "a while has no value to break with",
      CompileError("[1] >> for n { while true { break n } }").Message);
  }

  [Fact]
  public void BreakWithAValueInAForInsideAWhile_IsAllowed()
  {
    Assert.Empty(CompileWithDiagnostics("while true { [1] >> for n { break n } }").Diagnostics);
  }

  // After the for, a break belongs to the outer loop again.
  [Fact]
  public void BreakAfterAForInAWhile_BelongsToTheWhile()
  {
    Assert.Equal(
      "a while has no value to break with",
      CompileError("while true { [1] >> for n { n }\nbreak 5 }").Message);
  }

  [Theory]
  [InlineData("[1] >> for n { n }\nn")]
  [InlineData("[1] >> for n { n }\n[2] >> for m { n }")]
  [InlineData("{ [1] >> for n { n }\nn }")]
  public void LoopVariable_IsGoneAfterTheFor(string source)
  {
    Assert.Equal("'n' is not defined", CompileError(source).Message);
  }

  [Fact]
  public void LoopVariable_IsNotMutable()
  {
    Assert.Equal("'n' is not mutable", CompileError("[1] >> for n { n + 1 => n }").Message);
  }

  // A loop variable shadows a global of the same name, which is visible
  // again after the for.
  [Fact]
  public void LoopVariable_ShadowsAGlobalUntilTheForEnds()
  {
    var code = Code("1 -> n\n[2] >> for n { n }\nn");

    Assert.Contains("GetLocal 3", code);
    Assert.Equal(["GetGlobal 0", "Pop"], code[^2..]);
  }

  // The loop variable is a local, so the body can read the globals.
  [Fact]
  public void ForBody_CanReadAndAssignGlobals()
  {
    Assert.Empty(CompileWithDiagnostics("0 -> mut sum\n[1, 2] >> for n { sum + n => sum }").Diagnostics);
  }

  [Fact]
  public void ForResult_CanBeBoundAndPipedOn()
  {
    Assert.Empty(CompileWithDiagnostics("[1] >> for n { n } -> xs\nxs >> for x { x } >> print").Diagnostics);
  }

  // A non-list iterable fails at Length, so the error underlines the
  // iterable rather than the whole loop.
  [Fact]
  public void Length_HasTheIterablesSpan()
  {
    const string source = "[1, 2] >> for n { n }";
    var chunk = Compile(source);
    var length = chunk.Instructions.ToList().FindIndex(i => i.Op == OpCode.Length);

    Assert.Equal("[1, 2]", Covered(source, chunk.Spans[length]));
  }

  [Fact]
  public void ErrorsInTheIterableAndTheBody_AreAllReported()
  {
    var (_, diagnostics) = CompileWithDiagnostics("xs >> for n { n + y }");

    Assert.Equal(["'xs' is not defined", "'y' is not defined"], diagnostics.Select(d => d.Message));
  }

  // The start, then the end, then MakeRange with 1 for an inclusive range:
  // the VM turns ..= into an exclusive end.
  [Theory]
  [InlineData("1..4", new[] { "Constant 1", "Constant 4", "MakeRange 0", "Pop" })]
  [InlineData("1..=3", new[] { "Constant 1", "Constant 3", "MakeRange 1", "Pop" })]
  [InlineData(
    "1 + 1..2 * 3",
    new[] { "Constant 1", "Constant 1", "Add", "Constant 2", "Constant 3", "Multiply", "MakeRange 0", "Pop" })]
  [InlineData(
    "{ 5 -> n\n0..n }",
    new[] { "Constant 5", "Constant 0", "GetLocal 0", "MakeRange 0", "PopUnder 1", "Pop" })]
  public void Range_CompilesBothBoundsThenMakesTheRange(string source, string[] expected)
  {
    Assert.Equal(expected, Code(source));
  }

  [Fact]
  public void MakeRange_HasTheRangesSpan()
  {
    const string source = "1..=3";
    var chunk = Compile(source);

    Assert.Equal(source, Covered(source, chunk.Spans[2]));
  }

  // A for over a range compiles like one over a list: only the iterable
  // differs, since Length and GetItem handle both.
  [Fact]
  public void ForOverARange_CompilesLikeAForOverAList()
  {
    var overRange = Code("0..1 >> for n { n }");
    var overList = Code("[0, 1] >> for n { n }");

    Assert.Equal(["Constant 0", "Constant 1", "MakeRange 0"], overRange[..3]);
    Assert.Equal(overList[3..], overRange[3..]);
  }

  [Fact]
  public void ErrorsInBothBounds_AreAllReported()
  {
    var (_, diagnostics) = CompileWithDiagnostics("a..b");

    Assert.Equal(["'a' is not defined", "'b' is not defined"], diagnostics.Select(d => d.Message));
  }

  // The functions are in the top-level chunk's constants, each with its own
  // chunk.
  private static FunctionObject Function(Chunk chunk, string name) =>
    chunk.Constants.Where(c => c.IsFunction).Select(c => c.AsFunction).Single(f => f.Name == name);

  private static string[] FunctionCode(string source, string name)
  {
    var function = Function(Compile(source), name);
    return [.. function.Chunk.Instructions.Select(i => Show(function.Chunk, i))];
  }

  // Every function is stored in its global before the first statement runs,
  // in source order.
  [Fact]
  public void Functions_AreStoredBeforeTheStatements()
  {
    Assert.Equal(
      ["Constant <fn a>", "SetGlobal 0", "Constant <fn b>", "SetGlobal 1", "Constant 1", "Pop"],
      Code("fn a() {}\nfn b() {}\n1"));
  }

  // Functions get their slots first, even when a variable is bound above them.
  [Fact]
  public void Functions_GetTheFirstGlobalSlots()
  {
    Assert.Equal(
      ["Constant <fn f>", "SetGlobal 0", "Constant 1", "SetGlobal 1"],
      Code("1 -> x\nfn f() {}"));
  }

  [Fact]
  public void GlobalCount_CountsTheFunctions()
  {
    Assert.Equal(3, ProgramGlobals(Compile("fn a() {}\nfn b() {}\n1 -> x")));
  }

  [Fact]
  public void FunctionObject_HasItsNameAndArity()
  {
    var function = Function(Compile("fn add(a: int, b: int): int { a + b }"), "add");

    Assert.Equal("add", function.Name);
    Assert.Equal(2, function.Arity);
  }

  [Fact]
  public void TwoFunctionsWithOneName_AreReportedAtTheSecond()
  {
    const string source = "fn f() {}\nfn f() {}";
    var error = CompileError(source);

    Assert.Equal("'f' is already defined", error.Message);
    Assert.Equal(2, error.Span.Start.Line);
  }

  [Fact]
  public void BindingAFunctionsName_IsAnError()
  {
    var error = CompileError("fn f() {}\n1 -> f");

    Assert.Equal("'f' is already defined", error.Message);
    Assert.Equal(2, error.Span.Start.Line);
  }

  // The value is still compiled, so errors inside it are reported too.
  [Fact]
  public void BindingAFunctionsName_StillCompilesTheValue()
  {
    var (_, diagnostics) = CompileWithDiagnostics("fn f() {}\nx -> f");

    Assert.Equal(["'x' is not defined", "'f' is already defined"], diagnostics.Select(d => d.Message));
  }

  // Only a function's name is taken: rebinding a variable still shadows it.
  [Fact]
  public void RebindingAVariableNextToFunctions_StillShadows()
  {
    Assert.Empty(CompileWithDiagnostics("fn f() {}\n1 -> x\n2 -> x").Diagnostics);
  }

  // A local may use a function's name for now; it shadows the function
  // until its block ends.
  [Fact]
  public void LocalWithAFunctionsName_ShadowsTheFunction()
  {
    var code = Code("fn f() {}\n{ 1 -> f\nf }\nf");

    Assert.Equal(["Constant 1", "GetLocal 0", "PopUnder 1", "Pop"], code[2..6]);
    Assert.Equal(["GetGlobal 0", "Pop"], code[^2..]);
  }

  // The body goes into the function's own chunk; the top-level chunk only
  // stores the function.
  [Fact]
  public void FunctionBody_IsCompiledIntoItsOwnChunk()
  {
    const string source = "fn double(x: int): int { x * 2 }";

    Assert.Equal(["Constant <fn double>", "SetGlobal 0"], Code(source));
    Assert.Equal(["GetLocal 1", "Constant 2", "Multiply", "Return"], FunctionCode(source, "double"));
  }

  // Slot 0 of a call frame is the function itself, so the parameters start
  // at slot 1.
  [Theory]
  [InlineData("a", "GetLocal 1")]
  [InlineData("b", "GetLocal 2")]
  [InlineData("c", "GetLocal 3")]
  public void Parameters_AreTheSlotsAfterTheFunction(string parameter, string expected)
  {
    Assert.Equal(
      [expected, "Return"],
      FunctionCode($"fn f(a: int, b: int, c: int): int {{ {parameter} }}", "f"));
  }

  // Without a return type a function returns none, whatever its body gives.
  [Theory]
  [InlineData("fn f(x: int) { x }", new[] { "GetLocal 1", "Pop", "Constant none", "Return" })]
  [InlineData("fn f() {}", new[] { "Constant none", "Pop", "Constant none", "Return" })]
  public void FunctionWithoutAReturnType_ReturnsNone(string source, string[] expected)
  {
    Assert.Equal(expected, FunctionCode(source, "f"));
  }

  // An explicit none return type means the same as a missing one.
  [Fact]
  public void FunctionReturningNone_ThrowsTheBodysValueAway()
  {
    Assert.Equal(
      FunctionCode("fn f(x: int) { x }", "f"),
      FunctionCode("fn f(x: int): none { x }", "f"));
  }

  // Any other return type keeps the body's value.
  [Theory]
  [InlineData("fn f(x: int): int { x }")]
  [InlineData("fn f(x: int): [int] { x }")]
  [InlineData("fn f(x: int): fn(int): none { x }")]
  public void FunctionWithAReturnType_ReturnsTheBodysValue(string source)
  {
    Assert.Equal(["GetLocal 1", "Return"], FunctionCode(source, "f"));
  }

  // The body's locals sit above the parameters and are dropped from under
  // the result before Return.
  [Fact]
  public void LocalsInAFunction_FollowTheParameters()
  {
    Assert.Equal(
      ["GetLocal 1", "Constant 1", "Add", "GetLocal 2", "PopUnder 1", "Return"],
      FunctionCode("fn f(a: int): int {\n  a + 1 -> b\n  b\n}", "f"));
  }

  [Fact]
  public void LoopInAFunction_UsesSlotsAboveTheParameters()
  {
    var code = FunctionCode("fn f(xs: [int]): [int] { xs >> for x { x } }", "f");

    Assert.Equal(["GetLocal 1", "Constant 0", "NewBuffer", "GetLocal 3", "GetLocal 2"], code[..5]);
    Assert.Contains("Append 4", code);
    Assert.Equal(["FinishList", "PopUnder 2", "Return"], code[^3..]);
  }

  [Fact]
  public void EachFunction_HasItsOwnConstants()
  {
    var chunk = Compile("fn f(): int { 7 }\n8");
    var function = Function(chunk, "f");

    Assert.Equal(["7"], function.Chunk.Constants.Select(c => c.ToString()));
    Assert.Equal(["<fn f>", "8"], chunk.Constants.Select(c => c.ToString()));
  }

  [Fact]
  public void Return_HasTheBodysSpan()
  {
    const string source = "fn f(): int { 1 }";
    var chunk = Function(Compile(source), "f").Chunk;

    Assert.Equal("{ 1 }", Covered(source, chunk.Spans[^1]));
  }

  // Bodies are compiled after the top-level statements, so they see every
  // global, and the last binding of a name.
  [Fact]
  public void FunctionBody_ReadsTopLevelVariables()
  {
    Assert.Equal(
      ["GetLocal 1", "GetGlobal 1", "Less", "Return"],
      FunctionCode("10 -> limit\nfn small(x: int): bool { x < limit }", "small"));
  }

  [Fact]
  public void FunctionBody_SeesTheLastBindingOfAName()
  {
    Assert.Equal(["GetGlobal 2", "Return"], FunctionCode("1 -> x\n2 -> x\nfn f(): int { x }", "f"));
  }

  [Fact]
  public void FunctionBody_CanAssignAMutableGlobal()
  {
    Assert.Contains("SetGlobal 1", FunctionCode("0 -> mut count\nfn bump() { count + 1 => count }", "bump"));
  }

  [Fact]
  public void FunctionBody_CanCallItself()
  {
    Assert.Equal(
      ["GetGlobal 0", "GetLocal 1", "Call 1", "Return"],
      FunctionCode("fn f(n: int): int { f(n) }", "f"));
  }

  [Theory]
  [InlineData("fn f(): int { y }", "'y' is not defined")]
  [InlineData("fn f(a: int) { 1 => a }", "'a' is not mutable")]
  [InlineData("fn f() { break }", "'break' must be inside a loop")]
  [InlineData("fn f() { continue }", "'continue' must be inside a loop")]
  [InlineData("fn f(xs: [int]) { xs >> for x { x }\nx }", "'x' is not defined")]
  public void ErrorsInAFunctionBody_AreReported(string source, string message)
  {
    Assert.Equal(message, CompileError(source).Message);
  }

  // Each function is compiled on its own: a loop around nothing at the top
  // level doesn't make a break in a body valid.
  [Fact]
  public void LoopsOfTheTopLevel_DoNotReachIntoABody()
  {
    Assert.Equal(
      "'break' must be inside a loop",
      CompileError("while false {}\nfn f() { break }").Message);
  }

  // A function's parameters and locals are only visible inside it.
  [Fact]
  public void ParameterOfAFunction_IsNotVisibleOutsideIt()
  {
    Assert.Equal("'x' is not defined", CompileError("fn f(x: int) { x }\nx").Message);
  }

  // A call pushes the callee, then its arguments in order, then Call with
  // the number of arguments.
  [Theory]
  [InlineData("f(1, 2)")]
  [InlineData("1 >> f(2)")]
  public void Call_PushesTheCalleeAndItsArguments(string call)
  {
    Assert.Equal(
      ["Constant <fn f>", "SetGlobal 0", "GetGlobal 0", "Constant 1", "Constant 2", "Call 2", "Pop"],
      Code($"fn f(a: int, b: int): int {{ a }}\n{call}"));
  }

  [Theory]
  [InlineData("f()", 0)]
  [InlineData("5 >> f", 1)]
  [InlineData("f(1, 2, 3)", 3)]
  public void Call_HasTheNumberOfArguments(string call, int count)
  {
    Assert.Contains($"Call {count}", Code($"fn f() {{}}\n{call}"));
  }

  // A call leaves one value, so it works inside a larger expression.
  [Fact]
  public void CallInsideAnExpression_LeavesOneValue()
  {
    Assert.Equal(
      ["Constant 10", "GetGlobal 0", "Call 0", "Add", "Pop"],
      Code("fn f(): int { 1 }\n10 + f()")[2..]);
  }

  [Fact]
  public void NestedCalls_CompileInnerFirst()
  {
    Assert.Equal(
      ["GetGlobal 0", "GetGlobal 0", "Constant 3", "Call 1", "Call 1", "Pop"],
      Code("fn f(x: int): int { x }\nf(f(3))")[2..]);
  }

  // Any expression can be called: here a function bound to a variable.
  [Fact]
  public void FunctionInAVariable_CanBeCalled()
  {
    Assert.Equal(
      ["GetGlobal 0", "SetGlobal 1", "GetGlobal 1", "Call 0", "Pop"],
      Code("fn f() {}\nf -> g\ng()")[2..]);
  }

  [Fact]
  public void Call_HasTheCallsSpan()
  {
    const string source = "fn f(x: int): int { x }\nf(1)";
    var chunk = Compile(source);
    var call = chunk.Instructions.ToList().FindIndex(i => i.Op == OpCode.Call);

    Assert.Equal("f(1)", Covered(source, chunk.Spans[call]));
  }

  [Fact]
  public void CallOfAnUndefinedName_IsAnError()
  {
    Assert.Equal("'foo' is not defined", CompileError("foo(1)").Message);
  }

  [Fact]
  public void CallOfAnUndefinedName_StillCompilesTheArguments()
  {
    var (_, diagnostics) = CompileWithDiagnostics("foo(x)");

    Assert.Equal(["'foo' is not defined", "'x' is not defined"], diagnostics.Select(d => d.Message));
  }

  private static string[] Messages(string source) =>
    [.. CompileWithDiagnostics(source).Diagnostics.Select(d => d.Message)];

  private const string Small = "fn small(x: int): bool { x < limit }\n";

  // A function used above the binding of a global it reads is a compile
  // error, reported at the use.
  [Fact]
  public void FunctionUsedBeforeAGlobalItReadsIsBound_IsReportedAtTheUse()
  {
    const string source = "small(5) >> print\n10 -> limit\n" + Small;
    var error = CompileError(source);

    Assert.Equal("'small' uses 'limit' before it is bound", error.Message);
    Assert.Equal("small", Covered(source, error.Span));
    Assert.Equal(1, error.Span.Start.Line);
  }

  [Theory]
  [InlineData("10 -> limit\nsmall(5) >> print\n" + Small)]
  [InlineData(Small + "10 -> limit\nsmall(5) >> print")]
  public void FunctionUsedAfterTheBind_IsFine(string source)
  {
    Assert.Empty(Messages(source));
  }

  // A function that is never used at the top level can't run before a bind.
  [Fact]
  public void FunctionNeverUsedAtTheTopLevel_IsNotChecked()
  {
    Assert.Empty(Messages(Small + "fn check(): bool { small(5) }\n10 -> limit"));
  }

  // What a function calls counts too: check reaches limit through small.
  [Fact]
  public void GlobalReadThroughAnotherFunction_IsChecked()
  {
    Assert.Equal(
      ["'check' uses 'limit' before it is bound"],
      Messages(Small + "fn check(): bool { small(5) }\ncheck() >> print\n10 -> limit"));
  }

  [Fact]
  public void GlobalReadThroughSeveralFunctions_IsChecked()
  {
    Assert.Equal(
      ["'a' uses 'x' before it is bound"],
      Messages("fn a(): int { b() }\nfn b(): int { c() }\nfn c(): int { x }\na() >> print\n1 -> x"));
  }

  // Recursion and mutual recursion form cycles; following the calls must
  // stop at a function it has already seen.
  [Fact]
  public void MutualRecursion_IsFollowedWithoutLoopingForever()
  {
    Assert.Equal(
      ["'is_even' uses 'flag' before it is bound"],
      Messages(
        "fn is_even(n: int): bool { if n == 0 { true } else { n - 1 >> is_odd } }\n" +
        "fn is_odd(n: int): bool { if n == 0 { flag } else { n - 1 >> is_even } }\n" +
        "3 >> is_even >> print\nfalse -> flag"));
  }

  [Fact]
  public void RecursionWithoutGlobals_IsFine()
  {
    Assert.Empty(Messages("fn loop(n: int): int { if n == 0 { 0 } else { loop(n - 1) } }\n3 >> loop >> print"));
  }

  // A function reads the last binding of a name, so a call between two
  // bindings uses the one that isn't there yet.
  [Fact]
  public void CallBetweenTwoBindings_IsReportedAgainstTheLastOne()
  {
    var error = Assert.Single(CompileWithDiagnostics("1 -> x\nfn f(): int { x }\nf() >> print\n2 -> x").Diagnostics);
    var bound = Assert.Single(error.RelatedLabels);

    Assert.Equal("'f' uses 'x' before it is bound", error.Message);
    Assert.Equal((4, "'x' is bound here"), (bound.Span.Start.Line, bound.Text));
  }

  [Fact]
  public void CallAfterTheLastBinding_IsFine()
  {
    Assert.Empty(Messages("1 -> x\nfn f(): int { x }\n2 -> x\nf() >> print"));
  }

  // The value is computed before the bind, so a function computing it
  // can't read the name being bound.
  [Fact]
  public void FunctionInTheValueOfItsOwnGlobal_IsReported()
  {
    Assert.Equal(["'f' uses 'x' before it is bound"], Messages("fn f(): int { x }\nf() -> x"));
  }

  // Any use of a function's name counts, since the function may be called
  // later through the value.
  [Fact]
  public void UseWithoutACall_IsCheckedToo()
  {
    Assert.Equal(
      ["'f' uses 'x' before it is bound"],
      Messages("fn f(): int { x }\nf -> g\n1 -> x\ng() >> print"));
  }

  [Fact]
  public void AssignmentInAFunction_CountsAsAUse()
  {
    Assert.Equal(
      ["'bump' uses 'count' before it is bound"],
      Messages("fn bump() { 1 => count }\nbump()\n0 -> mut count"));
  }

  [Fact]
  public void SeveralLateGlobals_AreEachReported()
  {
    Assert.Equal(
      ["'f' uses 'a' before it is bound", "'f' uses 'b' before it is bound"],
      Messages("fn f(): int { a + b }\nf() >> print\n1 -> a\n2 -> b"));
  }

  // The check is conservative: a use counts even where it never runs.
  [Theory]
  [InlineData("if false { f() }\n1 -> x")]
  [InlineData("while false { f() }\n1 -> x")]
  [InlineData("{ f() }\n1 -> x")]
  public void UseThatNeverRuns_IsStillReported(string program)
  {
    Assert.Equal(["'f' uses 'x' before it is bound"], Messages("fn f(): int { x }\n" + program));
  }

  // Only top-level variables count: a body's own locals and parameters with
  // the same name as a later global are not reads of that global.
  [Theory]
  [InlineData("fn f(): int {\n  1 -> x\n  x\n}\nf() >> print\n2 -> x")]
  [InlineData("fn f(x: int): int { x }\nf(1) >> print\n2 -> x")]
  public void LocalsAndParametersOfTheSameName_AreNotGlobals(string source)
  {
    Assert.Empty(Messages(source));
  }

  [Fact]
  public void FunctionsCallingFunctionsWithoutGlobals_AreFine()
  {
    Assert.Empty(Messages("fn one(): int { 1 }\nfn two(): int { one() + one() }\ntwo() >> print\n5 -> x"));
  }

  // The built-ins take the first global slots, in the order of the list,
  // and emit nothing: the VM fills their slots itself.
  [Fact]
  public void Builtins_TakeTheFirstSlotsAndEmitNothing()
  {
    var chunk = Compile("");

    Assert.Equal(BuiltinCount, chunk.GlobalCount);
    Assert.Empty(chunk.Instructions);
  }

  [Theory]
  [InlineData("print", "GetGlobal print")]
  [InlineData("length", "GetGlobal length")]
  public void Builtin_IsReadFromItsGlobal(string name, string expected)
  {
    Assert.Equal([expected, "Pop"], Code(name));
  }

  [Fact]
  public void BuiltinInAFunctionBody_IsReadFromItsGlobal()
  {
    Assert.Equal(
      ["GetGlobal print", "GetLocal 1", "Call 1", "Return"],
      FunctionCode("fn f(s: string): none { s >> print }", "f")[..3].Append("Return").ToArray());
  }

  // A program's own function with a built-in's name gets a slot of its own
  // after the built-ins, and every use of the name goes there, also above it.
  [Fact]
  public void FunctionWithABuiltinsName_GetsItsOwnSlot()
  {
    Assert.Equal(
      ["Constant <fn print>", "SetGlobal 0", "GetGlobal 0", "Constant 1", "Call 1", "Pop"],
      Code("1 >> print\nfn print(x: int) {}"));
  }

  [Fact]
  public void TwoFunctionsWithABuiltinsName_AreReportedAtTheSecond()
  {
    var error = CompileError("fn print(x: int) {}\nfn print(x: int) {}");

    Assert.Equal("'print' is already defined", error.Message);
    Assert.Equal(2, error.Span.Start.Line);
  }

  // A variable may take a built-in's name; from then on the name means the
  // variable, while uses above the bind still read the built-in.
  [Fact]
  public void VariableWithABuiltinsName_ShadowsItFromItsBind()
  {
    Assert.Equal(
      ["GetGlobal print", "Constant 1", "Call 1", "Pop", "Constant 2", "SetGlobal 0", "GetGlobal 0", "Pop"],
      Code("1 >> print\n2 -> print\nprint"));
  }

  // The built-in has no binding of its own, so a function using it is never
  // reported as using something bound too late.
  [Fact]
  public void FunctionUsingABuiltin_PassesTheUseBeforeBindCheck()
  {
    Assert.Empty(Messages("fn f() { \"x\" >> print }\nf()\n1 -> y"));
  }

  [Fact]
  public void FunctionUsingAVariableThatShadowsABuiltin_IsChecked()
  {
    Assert.Equal(
      ["'f' uses 'length' before it is bound"],
      Messages("fn f(): int { length }\nf() >> print\n5 -> length"));
  }
}
