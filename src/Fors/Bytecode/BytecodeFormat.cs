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
    EnumCase = 6,
    // A new tag needs no new version: older files never hold one.
    Float = 7,
    // An enum case whose values have names: EnumCase's fields, then the names.
    NamedEnumCase = 8,
    // A function written before in the same file, by its number (in the
    // order functions are first written).
    FunctionReference = 9,
  }

  public static ReadOnlySpan<byte> MagicBytes => "FORS"u8;

  // 2: positions name their file (an index into a table after the source
  // name), for modules.
  // 3: the project folder, after the source name, for std.project.path.
  // 4: int constants are 64 bits.
  public const int Version = 4;
}
