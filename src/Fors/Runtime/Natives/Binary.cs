using System.Text;

namespace Fors.Runtime.Natives;

// std.binary: bytes as text, as a list, as hex, and searching them. Making
// them, counting, reading one, slicing and joining are the prelude's
// `bytes`, `length`, `get`, `slice` and `++`.
internal static class Binary
{
  private const string Module = Modules.Binary;

  private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    // Valid UTF-8 as text; anything else an Err saying where it stops.
    Native("to_text", 1, (_, arguments) =>
    {
      var data = arguments[0].AsBytes;
      try
      {
        return Results.Ok(Value.String(StrictUtf8.GetString(data)));
      }
      catch (DecoderFallbackException ex)
      {
        return Results.Err(Value.String($"the bytes aren't UTF-8 (at byte {ex.Index})"));
      }
    }),

    Native("to_list", 1, (_, arguments) =>
    {
      var data = arguments[0].AsBytes;
      var items = new Value[data.Length];
      for (var i = 0; i < data.Length; i++)
      {
        items[i] = Value.Int(data[i]);
      }

      return Value.List(items);
    }),

    // Two lowercase hex digits a byte.
    Native("to_hex", 1, (_, arguments) => Value.String(Convert.ToHexStringLower(arguments[0].AsBytes))),

    Native("from_hex", 1, (_, arguments) =>
    {
      var text = arguments[0].AsString;
      if (text.Length % 2 != 0 || !text.All(char.IsAsciiHexDigit))
      {
        return Results.Err(Value.String($"\"{text}\" isn't hex: two digits, 0-9 and a-f, a byte"));
      }

      return Results.Ok(Value.Bytes(Convert.FromHexString(text)));
    }),

    Native("index_of", 2, (_, arguments) =>
    {
      var at = arguments[0].AsBytes.IndexOf(arguments[1].AsBytes);
      return at < 0 ? Value.None : Value.Int(at);
    }),

    Native("starts_with", 2, (_, arguments) => Value.Bool(arguments[0].AsBytes.StartsWith(arguments[1].AsBytes))),

    Native("ends_with", 2, (_, arguments) => Value.Bool(arguments[0].AsBytes.EndsWith(arguments[1].AsBytes))),
  ];

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation) =>
    new(name, arity, implementation, Module);
}
