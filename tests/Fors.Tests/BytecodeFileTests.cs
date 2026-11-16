using System.Runtime.CompilerServices;
using Fors.Bytecode;
using Fors.Compiling;
using Fors.Runtime;

namespace Fors.Tests;

// ChunkWriter, ChunkReader and ChunkVerifier: a chunk written to bytes and
// read back must be the same chunk, and bytes that aren't a valid file,
// including numbers the compiler can't produce, must give a message rather
// than an exception.
public class BytecodeFileTests
{
  private const string SourceName = "prog.fors";

  private static readonly Span Nowhere = new(new Position(0, 1, 1), new Position(1, 1, 2));

  private static Chunk Compile(string source)
  {
    var parsed = Pipeline.Parse(source);
    Assert.Empty(parsed.Diagnostics);

    var diagnostics = new DiagnosticBag();
    var chunk = new Compiler(parsed.Program, diagnostics).Compile();
    Assert.Empty(diagnostics);
    return chunk;
  }

  private static (Chunk Chunk, string SourceName) Read(byte[] bytes)
  {
    Assert.True(ChunkReader.TryRead(bytes, out var chunk, out var sourceName, out var error), error);
    return (chunk, sourceName);
  }

  private static Chunk RoundTrip(Chunk chunk) => Read(ChunkWriter.Write(chunk, SourceName)).Chunk;

  // The smallest chunk the verifier accepts: room for the built-ins only.
  private static Chunk EmptyChunk() => new() { GlobalCount = Builtins.Functions.Count };

  // A top-level chunk whose only constant is a function with this body.
  private static Chunk WithFunction(Chunk body, int arity = 0)
  {
    var chunk = EmptyChunk();
    chunk.AddConstant(Value.Function(new FunctionObject("f", arity, body)));
    return chunk;
  }

  private static void AssertAccepted(Chunk chunk) => Read(ChunkWriter.Write(chunk, SourceName));

  // What names the bad number, so a loop over several says which one got
  // through.
  private static void AssertDamaged(Chunk chunk, string what = "the chunk")
  {
    var accepted = ChunkReader.TryRead(ChunkWriter.Write(chunk, SourceName), out _, out _, out var error);

    Assert.False(accepted, $"{what} was accepted");
    Assert.Equal("the file is damaged", error);
  }

  // A chunk with one instruction, as a statement on its own.
  private static Chunk WithInstruction(OpCode op, int operand)
  {
    var chunk = EmptyChunk();
    chunk.Add(op, Nowhere, operand);
    return chunk;
  }

  private static string ReadError(byte[] bytes)
  {
    Assert.False(ChunkReader.TryRead(bytes, out var chunk, out var sourceName, out var error));
    Assert.Null(chunk);
    Assert.Null(sourceName);
    return error;
  }

  // Compares everything a chunk holds, spans in full (not just the line and
  // column the disassembly shows), and function constants by their contents,
  // since a function read back is a new object.
  private static void AssertSameChunk(Chunk expected, Chunk actual)
  {
    Assert.Equal(expected.GlobalCount, actual.GlobalCount);
    Assert.Equal(expected.Instructions, actual.Instructions);
    Assert.Equal(expected.Spans, actual.Spans);
    Assert.Equal(expected.Constants.Count, actual.Constants.Count);
    for (var i = 0; i < expected.Constants.Count; i++)
    {
      var (want, got) = (expected.Constants[i], actual.Constants[i]);
      if (want.IsFunction)
      {
        Assert.True(got.IsFunction, $"constant {i} should be a function, found {got.Kind.Name()}");
        Assert.Equal(want.AsFunction.Name, got.AsFunction.Name);
        Assert.Equal(want.AsFunction.Arity, got.AsFunction.Arity);
        AssertSameChunk(want.AsFunction.Chunk, got.AsFunction.Chunk);
      }
      else if (want.Kind == ValueKind.EnumCase)
      {
        Assert.Equal(ValueKind.EnumCase, got.Kind);
        var (wantCase, gotCase) = (want.AsEnumCase, got.AsEnumCase);
        Assert.Equal((wantCase.EnumName, wantCase.Name, wantCase.Index, wantCase.Arity),
          (gotCase.EnumName, gotCase.Name, gotCase.Index, gotCase.Arity));
      }
      else
      {
        Assert.Equal(want, got);
      }
    }
  }

  // The length of the header for SourceName: an empty chunk is written as
  // three ints (its global count, instruction count and constant count).
  private static int HeaderLength() => ChunkWriter.Write(new Chunk(), SourceName).Length - 3 * sizeof(int);

  private static byte[] Patched(byte[] bytes, int offset, params byte[] replacement)
  {
    var copy = bytes.ToArray();
    replacement.CopyTo(copy, offset);
    return copy;
  }

  private static byte[] ValidFile() =>
    ChunkWriter.Write(Compile("fn f(n: int): int { n * 2 }\nf(21) >> print"), SourceName);

  public static TheoryData<string> Programs() => new(
    "",
    "1 + 2 * 3 >> print",
    "\"a\" ++ \"b\" >> print",
    "true && false || !true >> print",
    "none >> print",
    "-9223372036854775807 - 1 >> print",
    "\"\" >> print",
    "\"héj 👋\" >> length >> print",
    "5 -> x\n0 -> mut y\nx + 1 => y\ny >> print",
    "if 1 < 2 { \"yes\" } else 3 < 4 { \"maybe\" } else { \"no\" } >> print",
    "0 -> mut i\nwhile i < 10 { i + 1 => i\n if i == 5 { break } }",
    "[1, \"two\", [3]] >> print",
    "1..=10 >> for n { if n % 2 == 0 { continue }\n n * n } >> print",
    "{ 1 -> a\n { 2 -> b\n a + b } } >> print",
    "fn fib(n: int): int { if n < 2 { n } else { fib(n - 1) + fib(n - 2) } }\n20 >> fib >> print",
    "fn even(n: int): bool { if n == 0 { true } else { odd(n - 1) } }\n"
    + "fn odd(n: int): bool { if n == 0 { false } else { even(n - 1) } }\n"
    + "7 >> odd >> print",
    "fn greet(name: string) { \"hi \" ++ name >> print }\ngreet -> g\n\"Fors\" >> g",
    "use std.strings.chars\n\"abc\" >> chars >> get(1) >> print\n\"42\" >> int >> string >> write");

  [Theory]
  [MemberData(nameof(Programs))]
  public void RoundTrip_GivesTheSameChunk(string program)
  {
    var chunk = Compile(program);

    AssertSameChunk(chunk, RoundTrip(chunk));
  }

  [Theory]
  [MemberData(nameof(Programs))]
  public void RoundTrip_GivesTheSameDisassembly(string program)
  {
    var chunk = Compile(program);

    Assert.Equal(Disassembler.Disassemble(chunk), Disassembler.Disassemble(RoundTrip(chunk)));
  }

  private static string ExamplesDirectory([CallerFilePath] string thisFile = "") =>
    Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "examples"));

  public static TheoryData<string> Examples() => new(
    Directory.EnumerateFiles(ExamplesDirectory(), "*.fors").Order()
      .Select(Path.GetFileName)
      .Where(name => name != "scratch.fors")!);

  [Theory]
  [MemberData(nameof(Examples))]
  public void RoundTrip_OfAnExample_GivesTheSameChunk(string name)
  {
    var chunk = Compile(File.ReadAllText(Path.Combine(ExamplesDirectory(), name)));

    AssertSameChunk(chunk, RoundTrip(chunk));
  }

  [Fact]
  public void RoundTrip_KeepsEveryKindOfConstant()
  {
    var chunk = EmptyChunk();
    Value[] constants =
    [
      Value.None, Value.Int(0), Value.Int(int.MinValue), Value.Int(int.MaxValue), Value.Bool(true),
      Value.Bool(false), Value.String(""), Value.String("é\t\"👋\"\n"),
    ];
    foreach (var constant in constants)
    {
      chunk.AddConstant(constant);
    }

    Assert.Equal(constants, RoundTrip(chunk).Constants);
  }

  [Fact]
  public void RoundTrip_KeepsTheKindOfEachConstant()
  {
    // 0, false and none share a payload of 0; only the kind tells them apart.
    var chunk = EmptyChunk();
    chunk.AddConstant(Value.Int(0));
    chunk.AddConstant(Value.Bool(false));
    chunk.AddConstant(Value.None);

    Assert.Equal([ValueKind.Int, ValueKind.Bool, ValueKind.None], RoundTrip(chunk).Constants.Select(c => c.Kind));
  }

  // Pop ignores its operand, so the verifier lets any value through.
  [Fact]
  public void RoundTrip_KeepsOperandsOfAnySize()
  {
    var chunk = EmptyChunk();
    chunk.Add(OpCode.Pop, Nowhere, int.MaxValue);
    chunk.Add(OpCode.Pop, Nowhere, -1);
    chunk.Add(OpCode.Pop, Nowhere, int.MinValue);

    Assert.Equal([int.MaxValue, -1, int.MinValue], RoundTrip(chunk).Instructions.Select(i => i.Operand));
  }

  // 1 is a valid operand for every opcode: a constant index with two
  // constants, a global slot, a jump target, a count and MakeRange's
  // inclusive flag.
  [Fact]
  public void RoundTrip_KeepsEveryOpcode()
  {
    var chunk = EmptyChunk();
    chunk.AddConstant(Value.Int(0));
    chunk.AddConstant(Value.String("field"));
    chunk.AddConstant(Value.EnumCase(new EnumCaseShape("Shape", "Circle", 0, 1)));
    foreach (var op in Enum.GetValues<OpCode>())
    {
      // a MatchSwitch of no pairs, since one of one needs a Constant and a
      // Jump right after it
      chunk.Add(op, Nowhere, op switch { OpCode.IsCase => 2, OpCode.MatchSwitch => 0, _ => 1 });
    }

    AssertSameChunk(chunk, RoundTrip(chunk));
  }

  [Fact]
  public void RoundTrip_KeepsSpansInFull()
  {
    var chunk = EmptyChunk();
    var span = new Span(new Position(1234, 56, 7), new Position(98765, 4321, 99));
    chunk.Add(OpCode.Pop, span);
    chunk.Add(OpCode.Pop, new Span(new Position(5, 1, 6), new Position(5, 1, 6)));

    Assert.Equal([span, new Span(new Position(5, 1, 6), new Position(5, 1, 6))], RoundTrip(chunk).Spans);
  }

  [Fact]
  public void RoundTrip_KeepsTheGlobalCount()
  {
    Assert.Equal(1000, RoundTrip(new Chunk { GlobalCount = 1000 }).GlobalCount);
  }

  // The compiler only declares functions at the top level, so a function
  // inside a function's chunk is built by hand.
  [Fact]
  public void RoundTrip_KeepsFunctionsInsideFunctions()
  {
    var innermost = new Chunk();
    innermost.Add(OpCode.Return, Nowhere);
    innermost.AddConstant(Value.String("deep"));
    var inner = new Chunk();
    inner.AddConstant(Value.Function(new FunctionObject("innermost", 0, innermost)));
    inner.Add(OpCode.Constant, Nowhere, 0);
    var outer = new Chunk { GlobalCount = Builtins.Functions.Count + 3 };
    outer.AddConstant(Value.Int(1));
    outer.AddConstant(Value.Function(new FunctionObject("inner", 2, inner)));
    outer.AddConstant(Value.Function(new FunctionObject("sibling", 1, new Chunk())));

    AssertSameChunk(outer, RoundTrip(outer));
  }

  [Theory]
  [InlineData("prog.fors")]
  [InlineData("examples/fizzbuzz.fors")]
  [InlineData(@"C:\some folder\räksmörgås 👋.fors")]
  [InlineData("")]
  public void RoundTrip_KeepsTheSourceName(string name)
  {
    Assert.Equal(name, Read(ChunkWriter.Write(EmptyChunk(), name)).SourceName);
  }

  [Fact]
  public void Write_GivesTheSameBytesEveryTime()
  {
    const string program = "fn f(n: int): int { n * 2 }\n\"x\" -> s\nf(21) >> print";

    Assert.Equal(ChunkWriter.Write(Compile(program), SourceName), ChunkWriter.Write(Compile(program), SourceName));
  }

  [Fact]
  public void File_StartsWithTheMagicBytesAndTheVersion()
  {
    var bytes = ChunkWriter.Write(new Chunk(), SourceName);

    Assert.Equal("FORS"u8.ToArray(), bytes[..4]);
    Assert.Equal(BytecodeFormat.Version, BitConverter.ToInt32(bytes, 4));
  }

  [Fact]
  public void AReadChunk_Runs()
  {
    var output = new StringWriter { NewLine = "\n" };

    var chunk = Read(ValidFile()).Chunk;

    Assert.Null(new VirtualMachine(chunk, output).Run());
    Assert.Equal("42\n", output.ToString());
  }

  [Fact]
  public void EmptyBytes_AreNotABytecodeFile()
  {
    Assert.Equal("not a Fors bytecode file", ReadError([]));
  }

  [Theory]
  [InlineData("FOR")]
  [InlineData("fors")]
  [InlineData("SLBC")]
  [InlineData("1 + 2 >> print")]
  public void OtherBytes_AreNotABytecodeFile(string text)
  {
    Assert.Equal("not a Fors bytecode file", ReadError(System.Text.Encoding.UTF8.GetBytes(text)));
  }

  [Theory]
  [InlineData(0)]
  [InlineData(1)]
  [InlineData(3)]
  [InlineData(5)]
  [InlineData(-1)]
  public void AnotherVersion_IsRefused(int version)
  {
    var bytes = Patched(ValidFile(), 4, BitConverter.GetBytes(version));

    Assert.Equal(
      $"built with another version of Fors (format {version}, expected {BytecodeFormat.Version})",
      ReadError(bytes));
  }

  [Fact]
  public void AnotherNumberOfBuiltins_IsRefused()
  {
    var bytes = Patched(ValidFile(), 8, BitConverter.GetBytes(Builtins.Functions.Count + 1));

    Assert.Equal("built with different built-ins, build it again", ReadError(bytes));
  }

  // The first built-in's name follows the count: a one-byte length, then
  // its text, whose first letter is changed here.
  [Fact]
  public void ABuiltinWithAnotherName_IsRefused()
  {
    var bytes = ValidFile();
    var changed = Patched(bytes, 13, (byte)(bytes[13] == (byte)'X' ? 'Y' : 'X'));

    Assert.Equal("built with different built-ins, build it again", ReadError(changed));
  }

  // Every cut through a valid file, from just after the magic bytes to one
  // byte short of the end, leaves something missing.
  [Fact]
  public void ATruncatedFile_IsIncomplete()
  {
    var bytes = ValidFile();

    for (var length = 4; length < bytes.Length; length++)
    {
      var error = ReadError(bytes[..length]);
      Assert.True(error == "the file is incomplete", $"cut after {length} of {bytes.Length} bytes: {error}");
    }
  }

  [Fact]
  public void ACutInTheMagicBytes_IsNotABytecodeFile()
  {
    var bytes = ValidFile();

    for (var length = 0; length < 4; length++)
    {
      Assert.Equal("not a Fors bytecode file", ReadError(bytes[..length]));
    }
  }

  [Theory]
  [InlineData(1)]
  [InlineData(100)]
  public void DataAfterTheEnd_IsRefused(int extra)
  {
    var bytes = ValidFile().Concat(new byte[extra]).ToArray();

    Assert.Equal("the file has unexpected data at the end", ReadError(bytes));
  }

  // The first instruction's opcode comes after the chunk's global count and
  // instruction count.
  [Fact]
  public void AnUnknownOpcode_IsRefused()
  {
    var chunk = new Chunk();
    chunk.Add(OpCode.Pop, Nowhere);
    var opcodeOffset = HeaderLength() + 2 * sizeof(int);

    var bytes = Patched(ChunkWriter.Write(chunk, SourceName), opcodeOffset, byte.MaxValue);

    Assert.Equal("unknown instruction", ReadError(bytes));
  }

  // A chunk without instructions has its first constant's tag right after
  // its three counts.
  [Fact]
  public void AnUnknownConstantTag_IsRefused()
  {
    var chunk = new Chunk();
    chunk.AddConstant(Value.Int(5));
    var tagOffset = HeaderLength() + 3 * sizeof(int);

    var bytes = Patched(ChunkWriter.Write(chunk, SourceName), tagOffset, 200);

    Assert.Equal("unknown constant", ReadError(bytes));
  }

  // A string's length is a 7-bit encoded int, which ends at the first byte
  // without its top bit; five bytes with it set don't fit in an int.
  [Fact]
  public void ADamagedStringLength_IsDamaged()
  {
    var sourceNameOffset = HeaderLength() - 1 - SourceName.Length;

    var bytes = Patched(ChunkWriter.Write(new Chunk(), SourceName), sourceNameOffset, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF);

    Assert.Equal("the file is damaged", ReadError(bytes));
  }

  // The verifier: the reader accepts the layout, then every number in it
  // must be one the compiler could have written.

  // The first instruction of ValidFile pushes the function f; its operand
  // follows the opcode byte.
  [Fact]
  public void ABuiltFileWithAConstantIndexChanged_IsDamaged()
  {
    var bytes = ValidFile();
    Assert.Equal(OpCode.Constant, Read(bytes).Chunk.Instructions[0].Op);
    var operandOffset = HeaderLength() + 2 * sizeof(int) + 1;

    Assert.Equal("the file is damaged", ReadError(Patched(bytes, operandOffset, BitConverter.GetBytes(99))));
  }

  // Trailing data is checked first, so a file that has both problems gets
  // the more specific message.
  [Fact]
  public void DataAfterTheEndOfADamagedChunk_IsReportedAsDataAfterTheEnd()
  {
    var bytes = ChunkWriter.Write(WithInstruction(OpCode.Constant, 5), SourceName).Concat(new byte[1]).ToArray();

    Assert.Equal("the file has unexpected data at the end", ReadError(bytes));
  }

  [Fact]
  public void AGlobalCountBelowTheBuiltins_IsDamaged()
  {
    foreach (var count in new[] { int.MinValue, -1, 0, Builtins.Functions.Count - 1 })
    {
      AssertDamaged(new Chunk { GlobalCount = count }, $"global count {count}");
    }
  }

  [Fact]
  public void AGlobalCountOfJustTheBuiltins_IsAccepted()
  {
    AssertAccepted(new Chunk { GlobalCount = Builtins.Functions.Count });
  }

  [Theory]
  [InlineData(-1)]
  [InlineData(2)]
  [InlineData(3)]
  [InlineData(int.MaxValue)]
  [InlineData(int.MinValue)]
  public void AConstantIndexOutsideThePool_IsDamaged(int index)
  {
    var chunk = WithInstruction(OpCode.Constant, index);
    chunk.AddConstant(Value.Int(10));
    chunk.AddConstant(Value.Int(20));

    AssertDamaged(chunk);
  }

  [Theory]
  [InlineData(0)]
  [InlineData(1)]
  public void AConstantIndexInsideThePool_IsAccepted(int index)
  {
    var chunk = WithInstruction(OpCode.Constant, index);
    chunk.AddConstant(Value.Int(10));
    chunk.AddConstant(Value.Int(20));

    AssertAccepted(chunk);
  }

  // Each chunk has its own pool: a function's constant index is checked
  // against the function's pool, not the top level's.
  [Fact]
  public void AConstantIndexInAFunction_IsCheckedAgainstItsOwnPool()
  {
    var body = new Chunk();
    body.Add(OpCode.Constant, Nowhere, 1);
    body.AddConstant(Value.Int(10));
    var chunk = WithFunction(body);
    chunk.AddConstant(Value.Int(20));

    AssertDamaged(chunk);
  }

  [Fact]
  public void AGlobalSlotOutsideTheGlobals_IsDamaged()
  {
    var count = Builtins.Functions.Count + 2;
    foreach (var op in new[] { OpCode.GetGlobal, OpCode.SetGlobal })
    {
      foreach (var slot in new[] { int.MinValue, -1, count, count + 1, int.MaxValue })
      {
        var chunk = new Chunk { GlobalCount = count };
        chunk.Add(op, Nowhere, slot);

        AssertDamaged(chunk, $"{op} {slot}");
      }
    }
  }

  [Fact]
  public void AGlobalSlotInsideTheGlobals_IsAccepted()
  {
    var count = Builtins.Functions.Count + 2;
    foreach (var op in new[] { OpCode.GetGlobal, OpCode.SetGlobal })
    {
      foreach (var slot in new[] { 0, count - 1 })
      {
        var chunk = new Chunk { GlobalCount = count };
        chunk.Add(op, Nowhere, slot);

        AssertAccepted(chunk);
      }
    }
  }

  // Only the top-level chunk's global count is used (a function's chunk
  // keeps 0), so a function's global slots are checked against it.
  [Fact]
  public void AGlobalSlotInAFunction_IsCheckedAgainstTheTopLevelCount()
  {
    var count = Builtins.Functions.Count + 2;
    var inside = new Chunk();
    inside.Add(OpCode.GetGlobal, Nowhere, count - 1);
    var outside = new Chunk();
    outside.Add(OpCode.GetGlobal, Nowhere, count);

    var accepted = WithFunction(inside);
    accepted.GlobalCount = count;
    var damaged = WithFunction(outside);
    damaged.GlobalCount = count;

    AssertAccepted(accepted);
    AssertDamaged(damaged);
  }

  // A jump may go to Count itself, the end of the chunk, but not past it.
  [Fact]
  public void AJumpTargetOutsideTheChunk_IsDamaged()
  {
    foreach (var op in new[] { OpCode.Jump, OpCode.JumpIfFalse, OpCode.ForNext })
    {
      foreach (var target in new[] { int.MinValue, -1, 4, 5, int.MaxValue })
      {
        var chunk = EmptyChunk();
        chunk.Add(OpCode.Pop, Nowhere);
        chunk.Add(op, Nowhere, target);
        chunk.Add(OpCode.Pop, Nowhere);

        AssertDamaged(chunk, $"{op} {target}");
      }
    }
  }

  [Fact]
  public void AJumpTargetInsideTheChunkOrAtItsEnd_IsAccepted()
  {
    foreach (var op in new[] { OpCode.Jump, OpCode.JumpIfFalse, OpCode.ForNext })
    {
      foreach (var target in new[] { 0, 1, 2, 3 })
      {
        var chunk = EmptyChunk();
        chunk.Add(OpCode.Pop, Nowhere);
        chunk.Add(op, Nowhere, target);
        chunk.Add(OpCode.Pop, Nowhere);

        AssertAccepted(chunk);
      }
    }
  }

  // The top level is longer than the function, so a target that is only
  // inside the top level must still be refused.
  [Fact]
  public void AJumpTargetInAFunction_IsCheckedAgainstItsOwnChunk()
  {
    var body = new Chunk();
    body.Add(OpCode.Jump, Nowhere, 3);
    body.Add(OpCode.Return, Nowhere);
    var chunk = WithFunction(body);
    for (var i = 0; i < 10; i++)
    {
      chunk.Add(OpCode.Pop, Nowhere);
    }

    AssertDamaged(chunk);
  }

  [Fact]
  public void ANegativeCount_IsDamaged()
  {
    foreach (var op in new[] { OpCode.Call, OpCode.MakeList, OpCode.PopUnder })
    {
      foreach (var count in new[] { int.MinValue, -1 })
      {
        AssertDamaged(WithInstruction(op, count), $"{op} {count}");
      }
    }
  }

  // Counts are checked against the stack's size, not its height at that
  // instruction, which the file doesn't store.
  [Fact]
  public void AnyCountTheStackCouldHold_IsAccepted()
  {
    foreach (var op in new[] { OpCode.Call, OpCode.MakeList, OpCode.PopUnder })
    {
      foreach (var count in new[] { 0, 1, 65_535 })
      {
        AssertAccepted(WithInstruction(op, count));
      }
    }
  }

  [Theory]
  [InlineData(0)]
  [InlineData(1)]
  public void MakeRangeWithAFlag_IsAccepted(int inclusive)
  {
    AssertAccepted(WithInstruction(OpCode.MakeRange, inclusive));
  }

  [Theory]
  [InlineData(-1)]
  [InlineData(2)]
  [InlineData(int.MaxValue)]
  public void MakeRangeWithAnythingElse_IsDamaged(int operand)
  {
    AssertDamaged(WithInstruction(OpCode.MakeRange, operand));
  }

  // Frame-relative slots aren't checked yet (decided): that needs the stack
  // height at each instruction. When a check is added, this test changes.
  [Fact]
  public void FrameSlotsOutsideTheStack_AreDamaged()
  {
    foreach (var op in new[] { OpCode.GetLocal, OpCode.SetLocal, OpCode.Append })
    {
      AssertDamaged(WithInstruction(op, -1), $"{op} -1");
      AssertDamaged(WithInstruction(op, 65_536), $"{op} 65536");
      AssertAccepted(WithInstruction(op, 65_535));
    }
  }

  // Counts of values on the stack can't be more than it holds, so a damaged
  // count can't ask for gigabytes.
  [Theory]
  [InlineData("MakeList")]
  [InlineData("MakeMap")]
  [InlineData("MakeTuple")]
  [InlineData("MakeVariant")]
  [InlineData("Interpolate")]
  [InlineData("Call")]
  public void ACountPastTheStack_IsDamaged(string name)
  {
    var op = Enum.Parse<OpCode>(name);
    AssertDamaged(WithInstruction(op, 65_536));
    AssertDamaged(WithInstruction(op, int.MaxValue));
  }

  [Fact]
  public void AHugeGlobalCount_IsDamaged()
  {
    AssertDamaged(new Chunk { GlobalCount = int.MaxValue });
  }

  // What the verifier can't see, the VM meets as an exception it never
  // expects from compiled code: from a file, that is damage, not a crash.
  // Each pushes a 1 first, or doesn't.
  public static TheoryData<string, int, bool> Unverifiable => new()
  {
    { "Return", 0, true }, // at the top level, with no call to return from
    { "Pop", 0, false }, // from an empty stack
    { "Append", 0, true }, // to a slot that holds no list being built
  };

  [Theory]
  [MemberData(nameof(Unverifiable))]
  public void RunningADamagedFile_SaysSo(string name, int operand, bool pushFirst)
  {
    var op = Enum.Parse<OpCode>(name);
    var chunk = EmptyChunk();
    if (pushFirst)
    {
      chunk.AddConstant(Value.Int(1));
      chunk.Add(OpCode.Constant, Nowhere, 0);
    }

    chunk.Add(op, Nowhere, operand);

    var result = Pipeline.RunBytecode(ChunkWriter.Write(chunk, SourceName), TextWriter.Null);

    Assert.Equal("the file is damaged", result.FileError);
  }

  [Theory]
  [InlineData(0, 1)]
  [InlineData(1, 0)]
  [InlineData(-1, 1)]
  public void APositionBeforeLineOneOrColumnOne_IsDamaged(int line, int column)
  {
    var chunk = EmptyChunk();
    var position = new Position(5, line, column);
    chunk.Add(OpCode.Pop, new Span(position, position));

    AssertDamaged(chunk);
  }

  [Theory]
  [InlineData(-1)]
  [InlineData(int.MinValue)]
  public void ANegativeArity_IsDamaged(int arity)
  {
    AssertDamaged(WithFunction(new Chunk(), arity));
  }

  [Theory]
  [InlineData(0)]
  [InlineData(1000)]
  public void AnArityThatIsNotNegative_IsAccepted(int arity)
  {
    AssertAccepted(WithFunction(new Chunk(), arity));
  }

  // The verifier follows function constants down, both into their
  // instructions and into their own constants.
  [Fact]
  public void DamageInAFunctionInsideAFunction_IsFound()
  {
    var badInstruction = new Chunk();
    badInstruction.Add(OpCode.Constant, Nowhere, 0);
    var badArity = new Chunk();
    badArity.AddConstant(Value.Function(new FunctionObject("g", -1, new Chunk())));

    foreach (var innermost in new[] { badInstruction, badArity })
    {
      var inner = new Chunk();
      inner.AddConstant(Value.Function(new FunctionObject("inner", 0, innermost)));

      AssertDamaged(WithFunction(inner));
    }
  }

  // Positions name their file, so code from a module keeps pointing at it.
  [Fact]
  public void RoundTrip_KeepsEachPositionsFile()
  {
    var chunk = EmptyChunk();
    var inModule = new Span(new Position(3, 1, 4) { File = "/p/common.fors" }, new Position(5, 1, 6) { File = "/p/common.fors" });
    var inOther = new Span(new Position(0, 2, 1) { File = "/p/shared/input.fors" }, new Position(1, 2, 2) { File = "/p/shared/input.fors" });
    chunk.Add(OpCode.Pop, inModule);
    chunk.Add(OpCode.Pop, Nowhere);
    chunk.Add(OpCode.Pop, inOther);

    var read = RoundTrip(chunk);

    Assert.Equal([inModule, Nowhere, inOther], read.Spans);
    Assert.Equal("/p/common.fors", read.Spans[0].Start.File);
    Assert.Null(read.Spans[1].Start.File);
  }

  [Fact]
  public void AFileIndexOutsideTheTable_IsDamaged()
  {
    var chunk = EmptyChunk();
    chunk.Add(OpCode.Pop, Nowhere);
    var bytes = ChunkWriter.Write(chunk, "prog.fors");

    // The first position's file index comes right after its three numbers.
    var header = 4 + 4 + 4 + Fors.Runtime.Builtins.Functions.Sum(f => 1 + System.Text.Encoding.UTF8.GetByteCount(f.FullPath))
                 + 1 + "prog.fors".Length + 1 + 4;
    var firstFile = header + 4 + 4 + 1 + 4 + 12;
    var patched = Patched(bytes, firstFile, BitConverter.GetBytes(7));

    Assert.Equal("the file is damaged", ReadError(patched));
  }
}
