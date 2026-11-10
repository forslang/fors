namespace Fors.Bytecode;

internal static class BytecodeFormat
{
  public enum ConstantTag : byte
  {
    None = 0,
    Int = 1,
    Bool = 2,
    String = 3,
    Function = 4,
    StructCreation = 5,
  }

  public static ReadOnlySpan<byte> MagicBytes => "FORS"u8;

  public const int Version = 1;
}
