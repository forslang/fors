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
  // A fixed number of values side by side: `(1, "a")`.
  Tuple,
  // A 64-bit IEEE double, kept bit for bit in the value's number.
  Float,
  // Each value at most once, in the order of map keys: Set[T].
  Set,
  // Bytes, each an int from 0 to 255, shared by slices as a list's items
  // are.
  Bytes,
  // A task, a scope or a channel of std.tasks: one thing shared between
  // tasks, the same only as itself.
  Handle,
}

internal static class ValueKindExtensions
{
  extension(ValueKind kind)
  {
    public string Name() => kind switch
    {
      ValueKind.None => "none",
      ValueKind.Int => "int",
      ValueKind.Float => "float",
      ValueKind.String => "string",
      ValueKind.Bool => "bool",
      ValueKind.List => "list",
      ValueKind.Range => "range",
      ValueKind.Map => "map",
      ValueKind.Set => "set",
      ValueKind.Bytes => "bytes",
      ValueKind.Handle => "handle",
      ValueKind.Function or ValueKind.NativeFunction => "function",
      ValueKind.Buffer => "buffer",
      ValueKind.Struct => "struct",
      ValueKind.StructCreation => "struct creation",
      ValueKind.Variant => "enum",
      ValueKind.Tuple => "tuple",
      ValueKind.EnumCase => "enum case",
      _ => kind.ToString(),
    };
  }
}
