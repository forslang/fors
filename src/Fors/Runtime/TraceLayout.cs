using System.Text;
using Fors.Bytecode;

namespace Fors.Runtime;

// The lines `fors run --trace` writes: the stage's position, its label and
// its value, in columns as wide as the program's widest position and label,
// so the stages of a chain line up.
internal sealed class TraceLayout(int positionWidth, int labelWidth)
{
  // The widths of the columns, which the native backend's lines use too.
  public int PositionWidth => positionWidth;

  public int LabelWidth => labelWidth;

  // The longest value shown; a longer one is cut with '…'.
  private const int MaxValueLength = 80;

  public static TraceLayout Measure(Chunk program)
  {
    var positionWidth = 0;
    var labelWidth = 0;
    Visit(program);
    return new TraceLayout(positionWidth, labelWidth);

    void Visit(Chunk chunk)
    {
      for (var i = 0; i < chunk.Count; i++)
      {
        if (chunk.Instructions[i].Op == OpCode.Trace)
        {
          positionWidth = Math.Max(positionWidth, PositionText(chunk.Spans[i].Start).Length);
          labelWidth = Math.Max(labelWidth, chunk.Constants[chunk.Instructions[i].Operand].AsString.Length);
        }
      }

      foreach (var constant in chunk.Constants.Where(c => c.IsFunction))
      {
        Visit(constant.AsFunction.Chunk);
      }
    }
  }

  // A value that reads exactly like its label (a literal starting a chain)
  // is shown once.
  public string Line(Position position, string label, Value value)
  {
    var text = Cut(Value.QuotedIfString(value, MaxValueLength), MaxValueLength);
    var line = new StringBuilder();
    line.Append(PositionText(position).PadRight(positionWidth)).Append("  ");
    if (text == label)
    {
      line.Append(text);
    }
    else
    {
      line.Append(label.PadRight(labelWidth)).Append("  ").Append(text);
    }

    return line.Append('\n').ToString();
  }

  // As dbg writes positions, with a module's file in front, from the
  // current folder as error frames show paths.
  internal static string PositionText(Position position)
  {
    var place = $"{position.Line}:{position.Column}";
    return position.File is { } file ? $"{Shown(file)}:{place}" : place;
  }

  private static string Shown(string file)
  {
    return Path.IsPathFullyQualified(file)
      ? Path.GetRelativePath(Environment.CurrentDirectory, file).Replace('\\', '/')
      : file;
  }

  // Cuts a text to at most max characters, the last one '…', never
  // between the halves of a surrogate pair.
  internal static string Cut(string text, int max)
  {
    if (text.Length <= max)
    {
      return text;
    }

    var kept = max - 1;
    if (char.IsHighSurrogate(text[kept - 1]))
    {
      kept--;
    }

    return text[..kept] + "…";
  }
}
