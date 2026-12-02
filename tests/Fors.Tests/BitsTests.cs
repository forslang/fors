namespace Fors.Tests;

// std.bits on the VM; LlvmTests runs the same functions natively against it.
public class BitsTests
{
  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run("use std.bits\n" + source, output));
    return output.ToString();
  }

  private static string Error(string source)
  {
    var errors = Pipeline.Run("use std.bits\n" + source, new StringWriter());
    return Assert.Single(errors).Message;
  }

  [Theory]
  [InlineData("12 >> bits.and(10)", "8")]
  [InlineData("12 >> bits.or(10)", "14")]
  [InlineData("12 >> bits.xor(10)", "6")]
  [InlineData("bits.not(0)", "-1")]
  [InlineData("bits.not(-9223372036854775808)", "9223372036854775807")]
  [InlineData("1 >> bits.shift_left(4)", "16")]
  [InlineData("1 >> bits.shift_left(63)", "-9223372036854775808")]
  [InlineData("3 >> bits.shift_left(63)", "-9223372036854775808")]
  [InlineData("-1 >> bits.shift_right(60)", "15")]
  [InlineData("-16 >> bits.shift_right_signed(2)", "-4")]
  [InlineData("16 >> bits.shift_right_signed(2)", "4")]
  [InlineData("5 >> bits.shift_right(0)", "5")]
  [InlineData("11 >> bits.count_ones", "3")]
  [InlineData("-1 >> bits.count_ones", "64")]
  [InlineData("0 >> bits.count_ones", "0")]
  public void EachFunction_WorksOnTheIntsBits(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Run($"{expression} >> print"));
  }

  [Theory]
  [InlineData("1 >> bits.shift_left(64)", "can't shift by 64 places (from 0 to 63)")]
  [InlineData("1 >> bits.shift_right(-1)", "can't shift by -1 places (from 0 to 63)")]
  [InlineData("1 >> bits.shift_right_signed(100)", "can't shift by 100 places (from 0 to 63)")]
  public void AShiftPast63Places_IsAnError(string expression, string expected)
  {
    Assert.Equal(expected, Error($"{expression} >> print"));
  }

  // The usual check value of CRC-32 (as PNG and zip use it), computed with
  // a table: "123456789" gives 0xCBF43926.
  [Fact]
  public void Crc32_IsWrittenWithThem()
  {
    Assert.Equal("3421780262\n", Run(Crc32Program));
  }

  public const string Crc32Program = """
    fn table(): [int] {
      0..256 >> for n {
        n -> mut c
        0..8 >> for _ {
          if c >> bits.and(1) == 1 { 3988292384 >> bits.xor(c >> bits.shift_right(1)) => c } else { c >> bits.shift_right(1) => c }
        }
        c
      }
    }
    fn crc32(data: bytes): int {
      table() -> entries
      4294967295 -> mut crc
      data >> for byte {
        entries >> get(crc >> bits.xor(byte) >> bits.and(255)) ?? 0 -> entry
        entry >> bits.xor(crc >> bits.shift_right(8)) => crc
      }
      crc >> bits.xor(4294967295)
    }
    "123456789" >> bytes >> crc32 >> print
    """;
}
