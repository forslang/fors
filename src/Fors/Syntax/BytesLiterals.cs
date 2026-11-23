namespace Fors.Syntax;

// `bytes("GIF")` or `bytes([0, 255])` with literals inside: what a struct
// field's default may be for a field of bytes, which has no literal of its
// own. Each compiler makes it a constant, so no `bytes` of the program's own
// can stand in for the prelude's there.
internal static class BytesLiterals
{
  public static byte[]? ValueOf(Expression expression) =>
    expression is CallExpression { Callee: NameExpression { Name: "bytes" }, Arguments: [var argument] }
      ? argument switch
      {
        StringLiteralExpression text => System.Text.Encoding.UTF8.GetBytes(text.Value),
        ListLiteralExpression list when list.Elements.All(e => e is IntLiteralExpression { Value: >= 0 and <= 255 })
          => [.. list.Elements.Select(e => (byte)((IntLiteralExpression)e).Value)],
        _ => null,
      }
      : null;
}
