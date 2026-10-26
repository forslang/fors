using System.Runtime.CompilerServices;
using Fors.Bytecode;
using Fors.Compiling;
using Fors.Runtime;

namespace Fors.Tests;

// ChunkWriter and ChunkReader: a chunk written to bytes and read back must
// be the same chunk, and bytes that aren't a valid file must give a
// message rather than an exception.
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
    "-2147483647 - 1 >> print",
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
    "\"abc\" >> chars >> get(1) >> print\n\"42\" >> int >> string >> write");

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
    var chunk = new Chunk();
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
    var chunk = new Chunk();
    chunk.AddConstant(Value.Int(0));
    chunk.AddConstant(Value.Bool(false));
    chunk.AddConstant(Value.None);

    Assert.Equal([ValueKind.Int, ValueKind.Bool, ValueKind.None], RoundTrip(chunk).Constants.Select(c => c.Kind));
  }

  [Fact]
  public void RoundTrip_KeepsOperandsOfAnySize()
  {
    var chunk = new Chunk();
    chunk.Add(OpCode.Jump, Nowhere, int.MaxValue);
    chunk.Add(OpCode.Jump, Nowhere, -1);
    chunk.Add(OpCode.Jump, Nowhere, int.MinValue);

    Assert.Equal([int.MaxValue, -1, int.MinValue], RoundTrip(chunk).Instructions.Select(i => i.Operand));
  }

  [Fact]
  public void RoundTrip_KeepsEveryOpcode()
  {
    var chunk = new Chunk();
    foreach (var op in Enum.GetValues<OpCode>())
    {
      chunk.Add(op, Nowhere, 7);
    }

    AssertSameChunk(chunk, RoundTrip(chunk));
  }

  [Fact]
  public void RoundTrip_KeepsSpansInFull()
  {
    var chunk = new Chunk();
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
    var outer = new Chunk { GlobalCount = 3 };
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
    Assert.Equal(name, Read(ChunkWriter.Write(new Chunk(), name)).SourceName);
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
  [InlineData(2)]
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
}
