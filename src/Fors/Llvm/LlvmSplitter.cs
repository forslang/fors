using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Fors.Llvm;

// A program's IR as several modules, for clang to compile side by side: a
// debug build's time is mostly clang reading the IR and generating code,
// each on one core per module. Linked, the parts make the same executable.
//
// A part is the same IR in every build in which its functions are the same,
// so the CLI keeps each part's object file and compiles only the parts that
// changed (see NativeBuild). The functions are cut into parts after the
// functions whose names say so (see EndsPart), a part about size bytes on
// average, so a function changed, added or removed changes its own part and
// no other; the emitter names what it writes by what it is, not by a count
// of what came before (see LlvmEmitter.Token). The variables and constants
// are defined in a part of their own, the first. What a part uses from
// another (an internal function or variable) is declared in it: internal
// definitions become hidden ones, which the linker joins across the parts
// but which nothing outside the executable sees, as internal ones weren't.
// A private constant (a string, whose address means nothing) is copied into
// each part that uses it. Each part has the types, the runtime's functions'
// declarations and the debug metadata its code refers to, the metadata
// numbered in the order the part uses it, with a compile unit of its own;
// only the first keeps the unit's types (the shapes of values, described
// once), but each has the program's variables, declared with their
// descriptions, as a debugger shows a frame's unit's variables (the Globals
// in VS Code).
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
    public List<string> Types { get; } = [];
  }

  public static IReadOnlyList<string> Split(string ir, int size)
  {
    var fixedLines = new StringBuilder();
    var types = new Dictionary<string, Definition>();
    var declares = new Dictionary<string, (int Order, string Line)>();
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
      else if (line.StartsWith('%') && line.IndexOf(" = type ", StringComparison.Ordinal) is > 0 and var equals)
      {
        // a type, in the parts whose code uses it
        types[line[..equals]] = new Definition(line[..equals], line, null, Private: true);
      }
      else if (line.StartsWith("declare ", StringComparison.Ordinal) && line.IndexOf('@') is > 0 and var name)
      {
        declares[NameAt(line, name)!] = (declares.Count, line);
      }
      else if (line.StartsWith("source_filename", StringComparison.Ordinal)
               || line.StartsWith("target ", StringComparison.Ordinal)
               || line.StartsWith("attributes ", StringComparison.Ordinal))
      {
        fixedLines.Append(line).Append('\n');
      }

      at = end + 1;
    }

    var typeNames = types.Keys.ToHashSet().GetAlternateLookup<ReadOnlySpan<char>>();
    Parallel.ForEach(globals.Concat(functions).Concat(types.Values), d => Scan(d, typeNames));
    var byName = new Dictionary<string, Definition>();
    foreach (var definition in globals.Concat(functions))
    {
      byName[definition.Name] = definition;
    }

    // the variables and constants, then the functions, cut where they say
    List<List<Definition>> parts = [[.. globals.Where(g => !g.Private)]];
    long filled = 0;
    foreach (var function in functions)
    {
      if (parts.Count == 1 || filled >= MostTimesSize * (long)size)
      {
        parts.Add([]);
        filled = 0;
      }

      parts[^1].Add(function);
      filled += function.Text.Length;
      if (EndsPart(function, size))
      {
        filled = long.MaxValue;
      }
    }

    if (parts[0].Count == 0)
    {
      parts.RemoveAt(0);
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

    var fixedText = fixedLines.ToString();
    var texts = new string[parts.Count];
    Parallel.For(0, parts.Count, p =>
    {
      var written = new HashSet<string>();
      var declared = new HashSet<string>();
      var usedTypes = new HashSet<string>();
      var usedDeclares = new List<(int Order, string Line)>();
      var pending = new Queue<Definition>(parts[p]);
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
          usedTypes.UnionWith(global.Types);
        }
      }

      while (pending.TryDequeue(out var definition))
      {
        definitions.Append(definition.Text).Append('\n');
        usedTypes.UnionWith(definition.Types);
        foreach (var name in definition.Names)
        {
          if (written.Contains(name) || declared.Contains(name))
          {
            continue;
          }

          if (!byName.TryGetValue(name, out var found))
          {
            if (declares.TryGetValue(name, out var runtime))
            {
              declared.Add(name);
              usedDeclares.Add(runtime);
            }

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
            usedTypes.UnionWith(found.Types);
          }
        }
      }

      // the types used, and the ones those are made of, in their order
      var typesToVisit = new Stack<string>(usedTypes);
      while (typesToVisit.TryPop(out var type))
      {
        foreach (var inner in types[type].Types.Where(usedTypes.Add))
        {
          typesToVisit.Push(inner);
        }
      }

      var body = new StringBuilder(fixedText.Length + declarations.Length + definitions.Length + 4096);
      body.Append(fixedText);
      foreach (var type in types.Values.Where(t => usedTypes.Contains(t.Name)))
      {
        body.Append(type.Text).Append('\n');
      }

      foreach (var (_, line) in usedDeclares.OrderBy(d => d.Order))
      {
        body.Append(line).Append('\n');
      }

      body.Append(declarations).Append(definitions);
      foreach (var line in named)
      {
        body.Append(line).Append('\n');
      }

      // the metadata the part refers to, and what that refers to, numbered
      // in the order it first does
      var bodyText = body.ToString();
      var numbers = new Dictionary<int, int>();
      var order = new List<int>();
      foreach (var id in NodesOutsideStrings(bodyText))
      {
        if (nodes.ContainsKey(id) && numbers.TryAdd(id, order.Count))
        {
          order.Add(id);
        }
      }

      for (var i = 0; i < order.Count; i++)
      {
        foreach (var reference in Node(order[i]).References)
        {
          if (nodes.ContainsKey(reference) && numbers.TryAdd(reference, order.Count))
          {
            order.Add(reference);
          }
        }
      }

      var text = new StringBuilder(bodyText.Length * 5 / 4);
      Renumber(bodyText, numbers, text);
      foreach (var id in order)
      {
        Renumber(Node(id).Line, numbers, text);
        text.Append('\n');
      }

      texts[p] = text.ToString();
      return;

      (string Line, int[] References) Node(int id) =>
        p > 0 && units.TryGetValue(id, out var unit) ? unit : nodes[id];
    });

    return texts;
  }

  // A part can be several times its size on average, when no function
  // ends it sooner.
  private const int MostTimesSize = 3;

  // Whether a part ends after the function: as likely as its size is a
  // part's size on average, by its name's hash, so it does in every build
  // whatever comes before it.
  private static bool EndsPart(Definition function, int size)
  {
    var hash = 14695981039346656037UL;
    foreach (var c in function.Name)
    {
      hash = (hash ^ c) * 1099511628211UL;
    }

    return hash % (ulong)Math.Max(1, size) < (ulong)function.Text.Length;
  }

  // The metadata nodes (`!12`) text refers to, but not in a string
  // (`c"…"` or `!"…"`, which ends on its line).
  private static IEnumerable<int> NodesOutsideStrings(string text)
  {
    var inString = false;
    for (var at = 0; at < text.Length; at++)
    {
      var c = text[at];
      if (c == '"')
      {
        inString = !inString;
      }
      else if (c == '\n')
      {
        inString = false;
      }
      else if (c == '!' && !inString && NodeAt(text, at) is ({ } number, _))
      {
        yield return number;
      }
    }
  }

  // text with each node outside a string renumbered.
  private static void Renumber(string text, Dictionary<int, int> numbers, StringBuilder into)
  {
    var inString = false;
    var copied = 0;
    for (var at = 0; at < text.Length; at++)
    {
      var c = text[at];
      if (c == '"')
      {
        inString = !inString;
      }
      else if (c == '\n')
      {
        inString = false;
      }
      else if (c == '!' && !inString && NodeAt(text, at) is ({ } number, var end)
               && numbers.TryGetValue(number, out var renumbered))
      {
        into.Append(text, copied, at + 1 - copied).Append(renumbered);
        copied = end;
        at = end - 1;
      }
    }

    into.Append(text, copied, text.Length - copied);
  }

  // The node `!12` at the index of its !, and where its number ends.
  private static (int? Number, int End) NodeAt(string text, int at)
  {
    var digits = at + 1;
    var number = 0;
    while (digits < text.Length && char.IsAsciiDigit(text[digits]))
    {
      number = number * 10 + (text[digits] - '0');
      digits++;
    }

    return digits > at + 1 && (digits == text.Length || !char.IsAsciiLetter(text[digits]))
      ? (number, digits)
      : (null, digits);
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

  // The global names and types a definition uses (a string's text may look
  // like one too, which only declares one more).
  private static void Scan(Definition definition, HashSet<string>.AlternateLookup<ReadOnlySpan<char>> types)
  {
    var text = definition.Text;
    for (var at = text.IndexOf('@'); at >= 0; at = text.IndexOf('@', at + 1))
    {
      if (NameAt(text, at) is { } name && name != definition.Name)
      {
        definition.Names.Add(name);
      }
    }

    for (var at = text.IndexOf('%'); at >= 0; at = text.IndexOf('%', at + 1))
    {
      var stop = at + 1;
      while (stop < text.Length && (char.IsAsciiLetterOrDigit(text[stop]) || text[stop] is '-' or '$' or '.' or '_'))
      {
        stop++;
      }

      if (types.TryGetValue(text.AsSpan(at, stop - at), out var type) && type != definition.Name)
      {
        definition.Types.Add(type);
      }
    }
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
