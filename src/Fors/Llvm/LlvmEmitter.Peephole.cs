using System.Text;

namespace Fors.Llvm;

// A pass over the finished IR that drops a retain and the release of the
// same value when nothing between them can give up a reference: reading a
// variable takes a reference, and a function that only reads its argument
// (`==`, `length`, writing a value as text) is followed by giving it up,
// which together change nothing. Within one basic block, the pair is
// dropped when every instruction between them is plain (one that doesn't
// hand the value on) or a call that only reads what it is given and never
// frees anything: the runtime's text functions and its builders, list
// equality and order, and the compiler's equality helpers. Any other call
// (the program's code, which could reassign a global that held the value)
// or any other release (which could free a block the value is inside) keeps
// every pair open across it as it was, as does a call whose function isn't
// a plain name (a pointer, a quoted name).
internal sealed partial class LlvmEmitter
{
  // Runtime functions that only read their arguments and free nothing.
  private static bool OnlyReads(ReadOnlySpan<char> function) => OnlyReads(function.ToString());

  private static bool OnlyReads(string function) =>
    function.StartsWith("@llvm.", StringComparison.Ordinal)
    || function.StartsWith("@equal.", StringComparison.Ordinal)
    || function.StartsWith("@same.", StringComparison.Ordinal)
    || function is "@fors_text_retain" or "@fors_list_retain" or "@fors_object_retain" or "@fors_alloc"
      or "@fors_builder_new" or "@fors_builder_limited" or "@fors_builder_full" or "@fors_builder_finish" or "@fors_list_new" or "@fors_list_equal"
      or "@fors_list_compare" or "@fors_list_write" or "@fors_list_slice" or "@fors_print_int"
      or "@fors_print_bool" or "@fors_print_text" or "@fors_print_error" or "@fors_trace"
    || function.StartsWith("@fors_write_", StringComparison.Ordinal)
    || function.StartsWith("@fors_text_", StringComparison.Ordinal) && function is not "@fors_text_release"
      and not "@fors_text_append_owned";

  // It reads the IR a line at a time, as spans of it: a program's IR is
  // hundreds of thousands of lines.
  private static string DropUselessPairs(string ir)
  {
    // the lines dropped, by where they start
    var dropped = new HashSet<int>();
    // retains still open in this block: the value, and the line
    var open = new Dictionary<string, int>();
    var openSpans = open.GetAlternateLookup<ReadOnlySpan<char>>();
    for (var at = 0; at < ir.Length;)
    {
      var end = ir.IndexOf('\n', at);
      end = end < 0 ? ir.Length : end;
      var line = ir.AsSpan(at, end - at);
      var start = at;
      at = end + 1;
      var trimmed = line.TrimStart();
      if (trimmed.StartsWith("call void @") && PairCall(trimmed) is var (function, value))
      {
        if (function is "fors_text_retain" or "fors_list_retain" or "fors_object_retain")
        {
          // a second retain of the same value: the first stays as it is
          open[value] = start;
          continue;
        }

        if (function is "fors_text_release" or "fors_list_release" || function.StartsWith("release."))
        {
          if (open.Remove(value, out var retained))
          {
            dropped.Add(retained);
            dropped.Add(start);
          }

          // any other release could free what an open value is inside
          open.Clear();
          continue;
        }
      }

      if (trimmed.Length == 0 || trimmed[0] == ';')
      {
        continue;
      }

      // a label, a branch, a return or a function's end: the block ends
      if (!line.StartsWith("  ") || trimmed.StartsWith("br ") || trimmed.StartsWith("ret")
          || trimmed.StartsWith("switch") || trimmed.StartsWith("unreachable"))
      {
        open.Clear();
        continue;
      }

      if (Calls(trimmed, out var called))
      {
        // a callee not read (a pointer's, a quoted name) may do anything
        if (called.IsEmpty || !OnlyReads(called))
        {
          open.Clear();
        }

        continue;
      }

      // a plain instruction: one that hands an open value on (stores it,
      // puts it in an aggregate, chooses it) keeps that one's pair
      if (open.Count > 0 && !IsReading(trimmed))
      {
        for (var i = trimmed.IndexOf('%'); i >= 0 && open.Count > 0;)
        {
          var name = NameAt(trimmed, i);
          openSpans.Remove(name);
          var next = trimmed[(i + name.Length)..].IndexOf('%');
          i = next < 0 ? -1 : i + name.Length + next;
        }
      }
    }

    if (dropped.Count == 0)
    {
      return ir;
    }

    var output = new StringBuilder(ir.Length);
    for (var at = 0; at < ir.Length;)
    {
      var end = ir.IndexOf('\n', at);
      end = end < 0 ? ir.Length : end + 1;
      if (!dropped.Contains(at))
      {
        output.Append(ir, at, end - at);
      }

      at = end;
    }

    return output.ToString();
  }

  // `call void @function(ptr %value)`, with a !dbg or not: the function's
  // name without its @, and the value.
  private static (string Function, string Value)? PairCall(ReadOnlySpan<char> call)
  {
    var rest = call["call void @".Length..];
    var open = rest.IndexOf("(ptr %");
    if (open < 0)
    {
      return null;
    }

    var function = rest[..open];
    var argument = rest[(open + "(ptr ".Length)..];
    var value = NameAt(argument, 0);
    var after = argument[value.Length..];
    if (!after.StartsWith(")"))
    {
      return null;
    }

    after = after[1..].TrimEnd();
    return after.IsEmpty || after.StartsWith(", !dbg !") ? (function.ToString(), value.ToString()) : null;
  }

  // Whether the instruction is a call, and the function it calls, with its
  // @ or %; empty when it isn't a name read here.
  private static bool Calls(ReadOnlySpan<char> instruction, out ReadOnlySpan<char> callee)
  {
    callee = [];
    var call = instruction.IndexOf("call ");
    if (call < 0 || call > 0 && instruction[call - 1] is not (' ' or '='))
    {
      return false;
    }

    // after the result's type: the first name, which the arguments follow
    var rest = instruction[(call + "call ".Length)..];
    var name = rest.IndexOfAny('@', '%');
    if (name >= 0)
    {
      var found = NameAt(rest, name);
      callee = name + found.Length < rest.Length && rest[name + found.Length] == '(' ? found : [];
    }

    return true;
  }

  // The `%name` or `@name` at start (letters, digits, `.`, `_`, `$`, `-`).
  private static ReadOnlySpan<char> NameAt(ReadOnlySpan<char> text, int start)
  {
    var stop = start + 1;
    while (stop < text.Length && (char.IsAsciiLetterOrDigit(text[stop]) || text[stop] is '.' or '_' or '$' or '-'))
    {
      stop++;
    }

    return text[start..stop];
  }

  // Plain instructions that read a value without handing it on.
  private static bool IsReading(ReadOnlySpan<char> instruction)
  {
    var equals = instruction.IndexOf(" = ");
    var operation = equals >= 0 ? instruction[(equals + 3)..] : instruction;
    return operation.StartsWith("icmp") || operation.StartsWith("getelementptr") || operation.StartsWith("load")
           || operation.StartsWith("ptrtoint") || operation.StartsWith("extractvalue");
  }
}
