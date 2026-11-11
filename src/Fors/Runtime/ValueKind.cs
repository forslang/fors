namespace Fors.Runtime;

internal enum ValueKind
{
  None,
  Int,
  String,
  Bool,
  List,
  Range,
  Map,
  Function,
  NativeFunction,
  Buffer,
  Struct,
  // The constant describing a struct to make; never a program's value.
  StructCreation,
  // A value of an enum: one of its cases.
  Variant,
  // The constant describing a case, to make or match; never a program's value.
  EnumCase,
}

internal static class ValueKindExtensions
{
  extension(ValueKind kind)
  {
    public string Name() => kind switch
    {
      ValueKind.None => "none",
      ValueKind.Int => "int",
      ValueKind.String => "string",
      ValueKind.Bool => "bool",
      ValueKind.List => "list",
      ValueKind.Range => "range",
      ValueKind.Map => "map",
      ValueKind.Function or ValueKind.NativeFunction => "function",
      ValueKind.Buffer => "buffer",
      ValueKind.Struct => "struct",
      ValueKind.StructCreation => "struct creation",
      ValueKind.Variant => "enum",
      ValueKind.EnumCase => "enum case",
      _ => kind.ToString(),
    };
  }
}
