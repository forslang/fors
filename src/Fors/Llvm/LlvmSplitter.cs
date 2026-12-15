using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Fors.Llvm;

// A program's IR as several modules, for clang to compile side by side: a
// debug build's time is mostly clang reading the IR and generating code,
// each on one core per module. Linked, the parts make the same executable.
//
// The functions are spread over the parts in order, about evenly by size;
// the variables and constants are all defined in the first. What a part
// uses from another (an internal function or variable) is declared in it:
// internal definitions become hidden ones, which the linker joins across
// the parts but which nothing outside the executable sees, as internal ones
// weren't. A private constant (a string, whose address means nothing) is
// copied into each part that uses it. Each part has the types, the
// runtime's functions' declarations and the debug metadata its code refers
// to, with a compile unit of its own; only the first keeps the unit's types
// (the shapes of values, described once), but each has the program's
// variables, declared with their descriptions, as a debugger shows a
// frame's unit's variables (the Globals in VS Code).
//
// It reads IR as LlvmEmitter writes it: types, globals, declarations and
// metadata a line each, a function from `define` to a `}` line.
public static partial class LlvmSplitter
{
  private sealed record Definition(string Name, string Text, string? Declaration, bool Private)
  {
    // what a variable's declaration carries for the debugger: its !dbg
    public bool Described { get; init; }

    public List<string> Names { get; } = [];
    public List<int> Nodes { get; } = [];
  }

  public static IReadOnlyList<string> Split(string ir, int count)
  {
    var common = new StringBuilder();
    var globals = new List<Definition>();
    var functions = new List<Definition>();
    var nodes = new Dictionary<int, (string Line, int[] References)>();
    var named = new List<string>();

    for (var at = 0; at < ir.Length;)
    {
      var end = ir.IndexOf('\n', at);
      end = end < 0 ? ir.Length : end;
      var line = ir[at..end];
      if (line.StartsWith("define ", StringComparison.Ordinal))
      {
        // to the function's `}` line
        var close = ir.IndexOf("\n}\n", end, StringComparison.Ordinal);
        close = close < 0 ? ir.Length : close + 2;
        functions.Add(Function(line, ir[(end + 1)..close]));
        at = Math.Min(close + 1, ir.Length);
        continue;
      }

      if (line.StartsWith('@'))
      {
        globals.Add(Global(line));
      }
      else if (line.StartsWith('!'))
      {
        if (NodeLine().Match(line) is { Success: true } node)
        {
          nodes[int.Parse(node.Groups[1].Value, CultureInfo.InvariantCulture)] =
            (line, [.. NodesIn(line, line.IndexOf('=') + 1)]);
        }
        else
        {
          named.Add(line);
        }
      }
      else if (line.StartsWith('%') || line.StartsWith("declare ", StringComparison.Ordinal)
               || line.StartsWith("source_filename", StringComparison.Ordinal)
               || line.StartsWith("target ", StringComparison.Ordinal)
               || line.StartsWith("attributes ", StringComparison.Ordinal))
      {
        common.Append(line).Append('\n');
      }

      at = end + 1;
    }

    Parallel.ForEach(globals.Concat(functions), Scan);
    var byName = new Dictionary<string, Definition>();
    foreach (var definition in globals.Concat(functions))
    {
      byName[definition.Name] = definition;
    }

    // the functions in order, a part's share each, the first counting the
    // variables and constants it holds
    var total = globals.Sum(g => (long)g.Text.Length) + functions.Sum(f => (long)f.Text.Length);
    var share = total / Math.Max(1, count) + 1;
    var parts = Enumerable.Range(0, count).Select(_ => new List<Definition>()).ToList();
    var part = 0;
    long filled = globals.Sum(g => (long)g.Text.Length);
    foreach (var function in functions)
    {
      if (filled >= share && part < count - 1)
      {
        part++;
        filled = 0;
      }

      parts[part].Add(function);
      filled += function.Text.Length;
    }

    // the compile units, which the parts after the first have without their
    // types
    var units = new Dictionary<int, (string Line, int[] References)>();
    foreach (var id in named.Where(n => n.StartsWith("!llvm.dbg.cu ", StringComparison.Ordinal))
               .SelectMany(n => NodesIn(n, 0)))
    {
      if (nodes.TryGetValue(id, out var unit))
      {
        var line = UnitTypes().Replace(unit.Line, "");
        units[id] = (line, [.. NodesIn(line, line.IndexOf('=') + 1)]);
      }
    }

    var commonText = common.ToString();
    var texts = new string[count];
    Parallel.For(0, count, p =>
    {
      var written = new HashSet<string>();
      var declared = new HashSet<string>();
      var wantedNodes = new List<int>();
      var pending = new Queue<Definition>(p == 0 ? [.. globals.Where(g => !g.Private), .. parts[p]] : parts[p]);
      var definitions = new StringBuilder();
      var declarations = new StringBuilder();
      foreach (var definition in pending)
      {
        written.Add(definition.Name);
      }

      if (p > 0)
      {
        foreach (var global in globals.Where(g => g.Described && !written.Contains(g.Name)))
        {
          declared.Add(global.Name);
          declarations.Append(global.Declaration).Append('\n');
          wantedNodes.AddRange(global.Nodes);
        }
      }

      while (pending.TryDequeue(out var definition))
      {
        definitions.Append(definition.Text).Append('\n');
        wantedNodes.AddRange(definition.Nodes);
        foreach (var name in definition.Names)
        {
          if (written.Contains(name) || declared.Contains(name) || !byName.TryGetValue(name, out var found))
          {
            continue;
          }

          if (found.Private)
          {
            written.Add(name);
            pending.Enqueue(found);
          }
          else if (found.Declaration is { } declaration)
          {
            declared.Add(name);
            declarations.Append(declaration).Append('\n');
          }
        }
      }

      var text = new StringBuilder(commonText.Length + declarations.Length + definitions.Length * 2);
      text.Append(commonText).Append(declarations).Append(definitions);
      foreach (var line in named)
      {
        text.Append(line).Append('\n');
        wantedNodes.AddRange(NodesIn(line, 0));
      }

      // the metadata the part refers to, and what that refers to
      var kept = new HashSet<int>();
      var nodesToVisit = new Stack<int>(wantedNodes);
      while (nodesToVisit.TryPop(out var id))
      {
        if (kept.Contains(id) || !nodes.TryGetValue(id, out var node))
        {
          continue;
        }

        if (p > 0 && units.TryGetValue(id, out var unit))
        {
          node = unit;
        }

        kept.Add(id);
        foreach (var reference in node.References)
        {
          nodesToVisit.Push(reference);
        }
      }

      foreach (var id in kept.Order())
      {
        text.Append(p > 0 && units.TryGetValue(id, out var unit) ? unit.Line : nodes[id].Line).Append('\n');
      }

      texts[p] = text.ToString();
    });

    return texts;
  }

  // The metadata nodes (`!12`) text refers to from start.
  private static IEnumerable<int> NodesIn(string text, int start)
  {
    for (var at = text.IndexOf('!', start); at >= 0; at = text.IndexOf('!', at + 1))
    {
      var digits = at + 1;
      var number = 0;
      while (digits < text.Length && char.IsAsciiDigit(text[digits]))
      {
        number = number * 10 + (text[digits] - '0');
        digits++;
      }

      if (digits > at + 1 && (digits == text.Length || !char.IsAsciiLetter(text[digits])))
      {
        yield return number;
      }
    }
  }

  // The global names and metadata nodes a definition uses (a string's
  // text may look like one too, which only declares or keeps one more).
  private static void Scan(Definition definition)
  {
    var text = definition.Text;
    for (var at = text.IndexOf('@'); at >= 0; at = text.IndexOf('@', at + 1))
    {
      if (NameAt(text, at) is { } name && name != definition.Name)
      {
        definition.Names.Add(name);
      }
    }

    definition.Nodes.AddRange(NodesIn(text, 0));
  }

  // `@name` or `@"name"` at the index of its @.
  private static string? NameAt(string text, int at)
  {
    var start = at + 1;
    if (start < text.Length && text[start] == '"')
    {
      var end = text.IndexOf('"', start + 1);
      return end < 0 ? null : text[at..(end + 1)];
    }

    var stop = start;
    while (stop < text.Length && (char.IsAsciiLetterOrDigit(text[stop]) || text[stop] is '-' or '$' or '.' or '_'))
    {
      stop++;
    }

    return stop == start ? null : text[at..stop];
  }

  // `define internal <type> @name(<parameters>) ... {`, declared in the
  // other parts as `declare hidden <type> @name(<parameters>)`.
  private static Definition Function(string header, string body)
  {
    var at = header.IndexOf('@');
    var name = NameAt(header, at)!;
    var open = at + name.Length;
    var close = Closing(header, open);
    var signature = header["define ".Length..(close + 1)];
    var isInternal = signature.StartsWith("internal ", StringComparison.Ordinal);
    if (isInternal)
    {
      signature = "hidden " + signature["internal ".Length..];
      header = "define " + signature + header[(close + 1)..];
    }

    return new Definition(name, header + "\n" + body, "declare " + signature, Private: false);
  }

  // `@name = internal [thread_local] [unnamed_addr] global|constant <type>
  // <value>`, declared in the other parts as `@name = external hidden
  // [thread_local] global|constant <type>`.
  private static Definition Global(string line)
  {
    var name = NameAt(line, 0)!;
    var words = line[(name.Length + " = ".Length)..];
    if (words.StartsWith("private ", StringComparison.Ordinal))
    {
      return new Definition(name, line, null, Private: true);
    }

    var kind = GlobalKind().Match(words);
    if (!kind.Success)
    {
      return new Definition(name, line, null, Private: false);
    }

    var typeStart = kind.Index + kind.Length;
    var typeEnd = TypeEnd(words, typeStart);
    var threadLocal = words[..kind.Index].Contains("thread_local", StringComparison.Ordinal) ? "thread_local " : "";
    var described = string.Concat(Attachment().Matches(words).Select(m => m.Value));
    var declaration = $"{name} = external hidden {threadLocal}{kind.Groups[1].Value} {words[typeStart..typeEnd]}{described}";
    if (words.StartsWith("internal ", StringComparison.Ordinal))
    {
      line = $"{name} = hidden {words["internal ".Length..]}";
    }

    return new Definition(name, line, declaration, Private: false) { Described = described.Length > 0 };
  }

  // Where the type starting at start ends: a bracketed one at its closing
  // bracket, any other at the next space.
  private static int TypeEnd(string text, int start)
  {
    if (start < text.Length && text[start] is '{' or '[' or '<')
    {
      return Closing(text, start) + 1;
    }

    var space = text.IndexOf(' ', start);
    return space < 0 ? text.Length : space;
  }

  // The bracket closing the one at open, nested brackets skipped.
  private static int Closing(string text, int open)
  {
    var depth = 0;
    for (var i = open; i < text.Length; i++)
    {
      switch (text[i])
      {
        case '(' or '{' or '[' or '<':
          depth++;
          break;
        case ')' or '}' or ']' or '>':
          depth--;
          if (depth == 0)
          {
            return i;
          }

          break;
      }
    }

    return text.Length - 1;
  }

  [GeneratedRegex(@"^!(\d+) = ")]
  private static partial Regex NodeLine();

  [GeneratedRegex(@"\b(global|constant) ")]
  private static partial Regex GlobalKind();

  [GeneratedRegex(@", retainedTypes: !\d+")]
  private static partial Regex UnitTypes();

  [GeneratedRegex(@", !dbg !\d+")]
  private static partial Regex Attachment();
}
