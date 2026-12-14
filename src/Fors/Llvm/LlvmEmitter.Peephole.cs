using System.Text;
using System.Text.RegularExpressions;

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
// every pair open across it as it was.
internal sealed partial class LlvmEmitter
{
  private static readonly Regex RetainCall =
    new(@"^\s*call void @(fors_text_retain|fors_list_retain|fors_object_retain)\(ptr (%[\w.]+)\)(, !dbg ![0-9]+)?\s*$");

  private static readonly Regex ReleaseCall =
    new(@"^\s*call void @(fors_text_release|fors_list_release|release\.\d+)\(ptr (%[\w.]+)\)(, !dbg ![0-9]+)?\s*$");

  private static readonly Regex CalledFunction = new(@"\bcall\b[^@%]*([@%][\w.]+)\(");

  private static readonly Regex Value = new(@"%[\w.]+");

  // Runtime functions that only read their arguments and free nothing.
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

  private static string DropUselessPairs(string ir)
  {
    var lines = ir.Split('\n');
    var dropped = new bool[lines.Length];
    // retains still open in this block: the value, and the line
    var open = new Dictionary<string, int>();
    for (var i = 0; i < lines.Length; i++)
    {
      var line = lines[i];
      if (RetainCall.Match(line) is { Success: true } retain)
      {
        // a second retain of the same value: the first stays as it is
        open[retain.Groups[2].Value] = i;
        continue;
      }

      if (ReleaseCall.Match(line) is { Success: true } release)
      {
        if (open.Remove(release.Groups[2].Value, out var at))
        {
          dropped[at] = true;
          dropped[i] = true;
        }

        // any other release could free what an open value is inside
        open.Clear();
        continue;
      }

      var trimmed = line.TrimStart();
      if (trimmed.Length == 0 || trimmed.StartsWith(';'))
      {
        continue;
      }

      // a label, a branch, a return or a function's end: the block ends
      if (!line.StartsWith("  ", StringComparison.Ordinal) || trimmed.StartsWith("br ", StringComparison.Ordinal)
          || trimmed.StartsWith("ret", StringComparison.Ordinal) || trimmed.StartsWith("switch", StringComparison.Ordinal)
          || trimmed.StartsWith("unreachable", StringComparison.Ordinal))
      {
        open.Clear();
        continue;
      }

      if (CalledFunction.Match(line) is { Success: true } call)
      {
        if (!OnlyReads(call.Groups[1].Value))
        {
          open.Clear();
        }

        continue;
      }

      // a plain instruction: one that hands an open value on (stores it,
      // puts it in an aggregate, chooses it) keeps that one's pair
      if (open.Count > 0 && !IsReading(trimmed))
      {
        foreach (Match used in Value.Matches(line))
        {
          open.Remove(used.Value);
        }
      }
    }

    var output = new StringBuilder(ir.Length);
    for (var i = 0; i < lines.Length; i++)
    {
      if (dropped[i])
      {
        continue;
      }

      output.Append(lines[i]);
      if (i < lines.Length - 1)
      {
        output.Append('\n');
      }
    }

    return output.ToString();
  }

  // Plain instructions that read a value without handing it on.
  private static bool IsReading(string instruction)
  {
    var operation = instruction.Contains(" = ", StringComparison.Ordinal)
      ? instruction[(instruction.IndexOf(" = ", StringComparison.Ordinal) + 3)..]
      : instruction;
    return operation.StartsWith("icmp", StringComparison.Ordinal)
           || operation.StartsWith("getelementptr", StringComparison.Ordinal)
           || operation.StartsWith("load", StringComparison.Ordinal)
           || operation.StartsWith("ptrtoint", StringComparison.Ordinal)
           || operation.StartsWith("extractvalue", StringComparison.Ordinal);
  }
}
