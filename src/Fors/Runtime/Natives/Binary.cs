using System.Text;

namespace Fors.Runtime.Natives;

// std.binary: bytes as text, as a list, as hex and base64, and searching them. Making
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

    // Base64 with the standard alphabet and padding, and the URL alphabet
    // (`-` and `_`) without; reading takes padding or none, but nothing
    // else around it, and only the form writing would give (no stray bits).
    Native("to_base64", 1, (_, arguments) => Value.String(Convert.ToBase64String(arguments[0].AsBytes))),

    Native("to_base64url", 1, (_, arguments) => Value.String(ToBase64Url(arguments[0].AsBytes))),

    Native("from_base64", 1, (_, arguments) => FromBase64(arguments[0].AsString, url: false)),

    Native("from_base64url", 1, (_, arguments) => FromBase64(arguments[0].AsString, url: true)),

    Native("index_of", 2, (_, arguments) =>
    {
      var at = arguments[0].AsBytes.IndexOf(arguments[1].AsBytes);
      return at < 0 ? Value.None : Value.Int(at);
    }),

    Native("starts_with", 2, (_, arguments) => Value.Bool(arguments[0].AsBytes.StartsWith(arguments[1].AsBytes))),

    Native("ends_with", 2, (_, arguments) => Value.Bool(arguments[0].AsBytes.EndsWith(arguments[1].AsBytes))),
  ];

  private static string ToBase64Url(ReadOnlySpan<byte> data) =>
    Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

  private static Value FromBase64(string text, bool url)
  {
    var bad = Results.Err(Value.String($"\"{text}\" isn't {(url ? "base64url" : "base64")}"));
    var unpadded = text.TrimEnd('=');
    var padding = text.Length - unpadded.Length;
    if (padding > 2 || (padding > 0 && text.Length % 4 != 0) || unpadded.Length % 4 == 1)
    {
      return bad;
    }

    var (plus, slash) = url ? ('-', '_') : ('+', '/');
    if (!unpadded.All(c => char.IsAsciiLetterOrDigit(c) || c == plus || c == slash))
    {
      return bad;
    }

    var standard = url ? unpadded.Replace('-', '+').Replace('_', '/') : unpadded;
    var data = Convert.FromBase64String(standard.PadRight((standard.Length + 3) / 4 * 4, '='));
    // Only the form writing gives: no bits left over after the last byte.
    var written = Convert.ToBase64String(data).TrimEnd('=');
    return written == standard ? Results.Ok(Value.Bytes(data)) : bad;
  }

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation) =>
    new(name, arity, implementation, Module);
}
