namespace Fors.Tests;

// Bytes: a built-in type, made from text (its UTF-8) or from ints from 0 to
// 255 with `bytes`, counted, read, sliced (sharing), joined, looped over,
// compared and printed as code; std.binary reads them as text, a list or
// hex, and searches them; files read and write them as they are.
public class BytesTests
{
  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output);
    Assert.Empty(errors);
    return output.ToString();
  }

  private static IReadOnlyList<Diagnostic> RunErrors(string source) => Pipeline.Run(source, new StringWriter());

  [Fact]
  public void Bytes_AreMadeFromTextOrInts()
  {
    const string source = """
      "hé" >> bytes >> print
      [0, 255] >> bytes >> print
      [] >> bytes >> print
      "" >> bytes >> length >> print
      """;

    Assert.Equal("bytes([104, 195, 169])\nbytes([0, 255])\nbytes([])\n0\n", Run(source));
  }

  [Theory]
  [InlineData("[1, 256] >> bytes", "256 is not a byte (bytes are from 0 to 255)")]
  [InlineData("[-1] >> bytes", "-1 is not a byte (bytes are from 0 to 255)")]
  [InlineData("\"abc\" >> bytes >> slice(-1..2)", "a slice can't start at -1 (positions count from 0)")]
  public void AWrongByte_IsARuntimeError(string source, string message)
  {
    Assert.Equal(message, Assert.Single(RunErrors(source + " >> print")).Message);
  }

  [Fact]
  public void Bytes_AreACollectionOfInts()
  {
    const string source = """
      "hé!" >> bytes -> b
      b >> length >> print
      b >> get(1) >> print
      b >> get(9) >> print
      b >> slice(1..3) >> print
      b >> slice(2..) >> print
      b >> slice(5..9) >> print
      (b ++ ([0] >> bytes)) >> print
      b >> for x { x + 1 } >> print
      """;

    Assert.Equal(
      "4\n195\nnone\nbytes([195, 169])\nbytes([169, 33])\nbytes([])\nbytes([104, 195, 169, 33, 0])\n[105, 196, 170, 34]\n",
      Run(source));
  }

  [Fact]
  public void Bytes_CompareByte_ByByte()
  {
    const string source = """
      (("a" >> bytes) == ([97] >> bytes)) >> print
      (([1, 2] >> bytes) < ([1, 3] >> bytes)) >> print
      (([1] >> bytes) < ([1, 0] >> bytes)) >> print
      [[2] >> bytes, [1, 9] >> bytes, [1] >> bytes] >> std.lists.sort >> print
      [([1] >> bytes): "one"] >> get([1] >> bytes) >> print
      Set([[3] >> bytes, [3] >> bytes]) >> length >> print
      "{[7] >> bytes}" >> print
      """;

    Assert.Equal(
      "true\ntrue\ntrue\n[bytes([1]), bytes([1, 9]), bytes([2])]\none\n1\nbytes([7])\n",
      Run(source));
  }

  [Fact]
  public void StdBinary_ReadsAndSearchesThem()
  {
    const string source = """
      use std.binary
      "hé" >> bytes >> binary.to_text >> print
      [255] >> bytes >> binary.to_text >> print
      [104, 105] >> bytes >> binary.to_list >> print
      [0, 171, 255] >> bytes >> binary.to_hex >> print
      "00ABff" >> binary.from_hex >> print
      "abc" >> binary.from_hex >> print
      "hello" >> bytes >> binary.index_of("ll" >> bytes) >> print
      "hello" >> bytes >> binary.index_of("x" >> bytes) >> print
      "hello" >> bytes >> binary.starts_with("he" >> bytes) >> print
      "hello" >> bytes >> binary.ends_with("he" >> bytes) >> print
      """;

    Assert.Equal(
      "Ok(\"hé\")\nErr(\"the bytes aren't UTF-8 (at byte 0)\")\n[104, 105]\n00abff\nOk(bytes([0, 171, 255]))\n" +
      "Err(\"\\\"abc\\\" isn't hex: two digits, 0-9 and a-f, a byte\")\n2\nnone\ntrue\nfalse\n",
      Run(source));
  }

  [Fact]
  public void AStructField_MayDefaultToBytesOfALiteral()
  {
    const string source = """
      struct Packet { kind: int, data: bytes = bytes([1, 2]), name: bytes = bytes("") }
      fn bytes(x: int): int { x }
      Packet(kind: 1) >> print
      """;

    Assert.Equal("Packet(kind: 1, data: bytes([1, 2]), name: bytes([]))\n", Run(source));
  }

  [Theory]
  [InlineData("struct P { data: bytes = bytes([300]) }", "a field's default must be a value, not code to run")]
  [InlineData("\"a\" ++ ([1] >> bytes) >> print", "expected string, found bytes")]
  [InlineData("([1] >> bytes) ++ \"a\" >> print", "expected bytes, found string")]
  [InlineData("[1.5] >> bytes >> print", "expected string or [int], found [float]")]
  public void BytesOfTheWrongKind_AreACompileError(string source, string message)
  {
    Assert.Contains(message, Pipeline.Compile(source).Diagnostics.Select(d => d.Message));
  }

  [Fact]
  public void Files_ReadAndWriteThemAsTheyAre()
  {
    var path = Path.Combine(Directory.CreateTempSubdirectory("fors-bytes-").FullName, "data.bin");
    try
    {
      var source = $$"""
        use std.io.files
        "{{path.Replace("\\", "/")}}" -> path
        [0, 255, 13, 10] >> bytes >> files.write_bytes(path) >> print
        [7] >> bytes >> files.append_bytes(path) >> print
        path >> files.read_bytes >> print
        """;

      Assert.Equal("Ok(none)\nOk(none)\nOk(bytes([0, 255, 13, 10, 7]))\n", Run(source));
      Assert.Equal([0, 255, 13, 10, 7], File.ReadAllBytes(path));
    }
    finally
    {
      Directory.Delete(Path.GetDirectoryName(path)!, true);
    }
  }
}
