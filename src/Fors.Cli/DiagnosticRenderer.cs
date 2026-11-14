using System.Globalization;
using System.Text;

namespace Fors.Cli;

// Draws a diagnostic as a frame around the source it is about, as Rust's
// and Gleam's compilers do:
//
//   error: 'lines' is not defined
//     ┌─ day1.fors:3:9
//     │
//   3 │ text >> lines >> for l { l >> print }
//     │         ^^^^^ did you mean 'std.strings.lines'?
//
// The primary span is marked with ^ and the hint, related places with - and
// their text, and notes follow as `= note:` lines. The location line keeps
// `file:line:col`, so terminals can still open it. Without the source (a
// built file whose source is gone), the places are listed as text instead.
public static class DiagnosticRenderer
{
  private const int TabWidth = 4;

  private const string Red = "\e[31m";
  private const string Yellow = "\e[33m";
  private const string Blue = "\e[34m";
  private const string Bold = "\e[1m";
  private const string Reset = "\e[0m";

  // files gives the shown path and source of another file a related place
  // is in (a module); without it, or without that file's source, such a
  // place is listed as `file:line:col: text`.
  public static string Render(Diagnostic diagnostic, string path, string? source, bool color,
    Func<string?, (string Path, string? Source)>? files = null)
  {
    var output = new StringBuilder();
    var warning = diagnostic.Severity == DiagnosticSeverity.Warning;
    var accent = warning ? Yellow : Red;
    output.Append($"{Paint(warning ? "warning" : "error", accent + Bold, color)}"
                  + $"{Paint($": {diagnostic.Message}", Bold, color)}\n");

    if (source is null)
    {
      RenderWithoutSource(output, diagnostic, path, color, files);
      return output.ToString();
    }

    var labels = new List<Label> { new(diagnostic.Span, diagnostic.Hint, Primary: true) };
    labels.AddRange(diagnostic.RelatedLabels.Select(l => new Label(l.Span, l.Text, Primary: false)));

    // The diagnostic's own file first, then each other file in the order
    // its places come up.
    var sections = labels
      .GroupBy(l => l.Span.Start.File == diagnostic.File ? diagnostic.File : l.Span.Start.File)
      .Select(g => (File: g.Key, Labels: g.ToList()))
      .ToList();

    var gutter = labels.Max(l => l.Span.Start.Line).ToString(CultureInfo.InvariantCulture).Length;
    var blank = new string(' ', gutter);
    var bar = Paint("│", Blue, color);
    foreach (var (file, group) in sections)
    {
      var (shownPath, text) = file == diagnostic.File ? (path, source) : files?.Invoke(file) ?? (file ?? path, null);
      // A place the text doesn't have (a file edited since it was built, or
      // a damaged one) is listed rather than drawn.
      if (text is not null && group.Any(l => l.Span.Start.Line < 1 || l.Span.Start.Line > text.Count(c => c == '\n') + 1))
      {
        text = null;
      }

      var first = group[0].Span.Start;
      if (file != diagnostic.File)
      {
        output.Append($"{blank} {bar}\n");
      }

      if (text is null)
      {
        foreach (var label in group)
        {
          var at = label.Span.Start;
          output.Append($"{blank} {Paint("·", Blue, color)} {shownPath}:{at.Line}:{at.Column}: {label.Text}\n");
        }

        continue;
      }

      output.Append($"{blank} {Paint("┌─", Blue, color)} {shownPath}:{first.Line}:{first.Column}\n");
      output.Append($"{blank} {bar}\n");
      AppendLines(output, text, group, gutter, color, accent);
    }

    foreach (var note in diagnostic.NoteLines)
    {
      output.Append($"{blank} {Paint("=", Blue, color)} {Paint("note", Bold, color)}: {note}\n");
    }

    return output.ToString();
  }

  // The source lines the labels are on, each with its marks under it, and
  // `·` where lines are left out.
  private static void AppendLines(StringBuilder output, string source, List<Label> labels, int gutter, bool color,
    string accent)
  {
    var lines = source.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
    var blank = new string(' ', gutter);
    var bar = Paint("│", Blue, color);
    int? previous = null;
    foreach (var lineNumber in labels.Select(l => l.Span.Start.Line).Distinct().Order())
    {
      if (previous is { } p && lineNumber > p + 1)
      {
        output.Append($"{blank} {Paint("·", Blue, color)}\n");
      }

      previous = lineNumber;
      var text = lineNumber - 1 < lines.Length ? lines[lineNumber - 1] : "";
      var number = Paint(lineNumber.ToString(CultureInfo.InvariantCulture).PadLeft(gutter), Blue, color);
      output.Append($"{number} {bar} {ExpandTabs(text)}".TrimEnd()).Append('\n');

      foreach (var label in labels.Where(l => l.Span.Start.Line == lineNumber).OrderBy(l => !l.Primary)
                 .ThenBy(l => l.Span.Start.Column))
      {
        var from = Width(Prefix(text, label.Span.Start.Column));
        var to = label.Span.End.Line == lineNumber ? Width(Prefix(text, label.Span.End.Column)) : Width(text);
        var marks = new string(label.Primary ? '^' : '-', Math.Max(1, to - from));
        var mark = Paint(label.Text is null ? marks : $"{marks} {label.Text}", label.Primary ? accent : Blue, color);
        output.Append($"{blank} {bar} {new string(' ', from)}{mark}\n");
      }
    }
  }

  // The one-line form, `file:line:col: error: message (hint)`, for scripts.
  public static string RenderShort(Diagnostic diagnostic, string path)
  {
    var start = diagnostic.Span.Start;
    var kind = diagnostic.Severity == DiagnosticSeverity.Warning ? "warning" : "error";
    return $"{path}:{start.Line}:{start.Column}: {kind}: {diagnostic.MessageWithHint}\n";
  }

  private static void RenderWithoutSource(StringBuilder output, Diagnostic diagnostic, string path, bool color,
    Func<string?, (string Path, string? Source)>? files)
  {
    var start = diagnostic.Span.Start;
    var hint = diagnostic.Hint is null ? "" : $": {diagnostic.Hint}";
    output.Append($"  {Paint("┌─", Blue, color)} {path}:{start.Line}:{start.Column}{hint}\n");
    foreach (var label in diagnostic.RelatedLabels)
    {
      // a place in another file (a module) with that file's path
      var file = label.Span.Start.File;
      var shown = file == diagnostic.File ? path : files?.Invoke(file).Path ?? file ?? path;
      output.Append($"  {Paint("·", Blue, color)} {shown}:{label.Span.Start.Line}:{label.Span.Start.Column}: {label.Text}\n");
    }

    foreach (var note in diagnostic.NoteLines)
    {
      output.Append($"  {Paint("=", Blue, color)} {Paint("note", Bold, color)}: {note}\n");
    }
  }

  // The text before a 1-based column, which counts UTF-16 units as Fors's
  // positions do; a column past the end gives the whole line.
  private static string Prefix(string line, int column) => line[..Math.Clamp(column - 1, 0, line.Length)];

  private static string ExpandTabs(string text) => text.Replace("\t", new string(' ', TabWidth));

  // How many terminal cells the text takes: wide East Asian characters and
  // emoji take two, combining marks and joiners none, a tab TabWidth.
  public static int Width(string text)
  {
    var width = 0;
    foreach (var rune in text.EnumerateRunes())
    {
      width += rune.Value == '\t' ? TabWidth : RuneWidth(rune);
    }

    return width;
  }

  private static int RuneWidth(Rune rune)
  {
    switch (Rune.GetUnicodeCategory(rune))
    {
      case UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format:
        return 0;
    }

    if (rune.Value == 0xFE0F)
    {
      return 0;
    }

    return rune.Value switch
    {
      >= 0x1100 and <= 0x115F => 2,
      >= 0x2E80 and <= 0x303E => 2,
      >= 0x3041 and <= 0x33FF => 2,
      >= 0x3400 and <= 0x4DBF => 2,
      >= 0x4E00 and <= 0x9FFF => 2,
      >= 0xA000 and <= 0xA4CF => 2,
      >= 0xAC00 and <= 0xD7A3 => 2,
      >= 0xF900 and <= 0xFAFF => 2,
      >= 0xFE30 and <= 0xFE4F => 2,
      >= 0xFF00 and <= 0xFF60 => 2,
      >= 0xFFE0 and <= 0xFFE6 => 2,
      >= 0x1F300 and <= 0x1F64F => 2,
      >= 0x1F680 and <= 0x1F6FF => 2,
      >= 0x1F7E0 and <= 0x1F7EB => 2,
      >= 0x1F900 and <= 0x1FAFF => 2,
      >= 0x1F200 and <= 0x1F2FF => 2,
      0x1F004 or 0x1F0CF or 0x1F18E or (>= 0x1F191 and <= 0x1F19A) => 2,
      // the symbols from U+2300 to U+2BFF shown as emoji (East Asian Wide)
      0x231A or 0x231B or (>= 0x23E9 and <= 0x23EC) or 0x23F0 or 0x23F3 or 0x25FD or 0x25FE or 0x2614 or 0x2615
        or (>= 0x2648 and <= 0x2653) or 0x267F or 0x2693 or 0x26A1 or 0x26AA or 0x26AB or 0x26BD or 0x26BE
        or 0x26C4 or 0x26C5 or 0x26CE or 0x26D4 or 0x26EA or 0x26F2 or 0x26F3 or 0x26F5 or 0x26FA or 0x26FD
        or 0x2705 or 0x270A or 0x270B or 0x2728 or 0x274C or 0x274E or (>= 0x2753 and <= 0x2755) or 0x2757
        or (>= 0x2795 and <= 0x2797) or 0x27B0 or 0x27BF or 0x2B1B or 0x2B1C or 0x2B50 or 0x2B55 => 2,
      >= 0x20000 and <= 0x3FFFD => 2,
      _ => 1,
    };
  }

  private static string Paint(string text, string style, bool color) => color ? $"{style}{text}{Reset}" : text;

  private sealed record Label(Span Span, string? Text, bool Primary);
}
