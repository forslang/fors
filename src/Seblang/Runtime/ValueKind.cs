namespace Seblang.Runtime;

internal enum ValueKind
{
  None,
  Int,
  String,
  Bool,
  List,
  Range,
  Function,
  NativeFunction,
  Buffer,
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
      ValueKind.Function or ValueKind.NativeFunction => "function",
      ValueKind.Buffer => "buffer",
      _ => kind.ToString(),
    };
  }
}
