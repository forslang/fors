using System.Text;

namespace Fors.Llvm;

// A debug build keeps the frames of calls that can't recurse. The emitter
// marks a call in tail position `musttail` (to a function with the same
// parameter types, see LlvmEmitter.TailCall) or `tail`, and the backend
// makes either a jump, even at -O0 when it can, so deep recursion runs in
// constant stack as on the VM; but then the caller is gone from the
// debugger's call stack. Only calls that are part of a recursion need
// that: a marked call keeps its mark when it is on a cycle of marked calls
// (a recursion through any other call grows the stack anyway), and the
// rest become plain calls. A call through a function's value (a lambda, a
// function passed by name) can reach any function whose address the
// program takes.
public static class LlvmTailCalls
{
  private static readonly string[] Marks = ["musttail call ", "tail call "];

  public static string KeepFrames(string ir)
  {
    var calls = new List<(int At, int Length, string Caller, string? Callee)>();
    var functions = Functions(ir);
    if (functions.Count == 0)
    {
      return ir;
    }

    var starts = functions.Select(f => f.Start).ToArray();
    for (var at = ir.IndexOf("tail call ", StringComparison.Ordinal); at >= 0;
         at = ir.IndexOf("tail call ", at + 1, StringComparison.Ordinal))
    {
      // `musttail call` or `tail call`, after a space (`%t = tail call`)
      var mark = Marks.FirstOrDefault(m => at + "tail call ".Length - m.Length >= 1
        && string.CompareOrdinal(ir, at + "tail call ".Length - m.Length, m, 0, m.Length) == 0
        && ir[at + "tail call ".Length - m.Length - 1] == ' ');
      if (mark is null)
      {
        continue;
      }

      var start = at + "tail call ".Length - mark.Length;
      var index = Array.BinarySearch(starts, start);
      var caller = functions[index >= 0 ? index : ~index - 1].Name;
      calls.Add((start, mark.Length, caller, Callee(ir, at + "tail call ".Length)));
    }

    if (calls.Count == 0)
    {
      return ir;
    }

    var defined = functions.Select(f => f.Name).ToHashSet();
    var taken = calls.Any(c => c.Callee is null) ? Taken(ir, defined) : [];
    var edges = new Dictionary<string, List<string>>();
    foreach (var (_, _, caller, callee) in calls)
    {
      if (!edges.TryGetValue(caller, out var targets))
      {
        edges[caller] = targets = [];
      }

      if (callee is null)
      {
        targets.AddRange(taken);
      }
      else if (defined.Contains(callee))
      {
        targets.Add(callee);
      }
    }

    var component = Components(edges);
    var output = new StringBuilder(ir.Length);
    var copied = 0;
    foreach (var (at, length, caller, callee) in calls)
    {
      var recursive = component.TryGetValue(caller, out var own) && (callee is null
        ? taken.Any(t => component.TryGetValue(t, out var other) && other == own)
        : component.TryGetValue(callee, out var other) && other == own);
      if (!recursive)
      {
        output.Append(ir, copied, at - copied).Append("call ");
        copied = at + length;
      }
    }

    return output.Append(ir, copied, ir.Length - copied).ToString();
  }

  // Each defined function's name and where its `define` line starts, in
  // order.
  private static List<(int Start, string Name)> Functions(string ir)
  {
    var functions = new List<(int, string)>();
    for (var at = ir.StartsWith("define ", StringComparison.Ordinal) ? 0 : ir.IndexOf("\ndefine ", StringComparison.Ordinal);
         at >= 0;
         at = ir.IndexOf("\ndefine ", at + 1, StringComparison.Ordinal))
    {
      var start = ir[at] == '\n' ? at + 1 : at;
      var end = ir.IndexOf('\n', start);
      var name = ir.IndexOf('@', start, (end < 0 ? ir.Length : end) - start) is var sign and >= 0
        ? NameAt(ir, sign)
        : null;
      if (name is not null)
      {
        functions.Add((start, name));
      }
    }

    return functions;
  }

  // A call's function, `@name`, after its return type; null for a call
  // through a value (`%code`).
  private static string? Callee(string ir, int from)
  {
    var end = ir.IndexOf('(', from);
    var sign = ir.IndexOfAny(['@', '%'], from);
    // a return type of a struct has no ( before the callee, so the first @
    // or % before the ( is the callee
    return sign < 0 || end < 0 || sign > end || ir[sign] == '%' ? null : NameAt(ir, sign);
  }

  // The defined functions whose address is taken: named anywhere but as the
  // function a call calls (or a definition defines), which a ( follows.
  private static HashSet<string> Taken(string ir, HashSet<string> defined)
  {
    var taken = new HashSet<string>();
    for (var at = ir.IndexOf('@'); at >= 0; at = ir.IndexOf('@', at + 1))
    {
      if (NameAt(ir, at) is { } name && defined.Contains(name)
          && (at + name.Length >= ir.Length || ir[at + name.Length] != '('))
      {
        taken.Add(name);
      }
    }

    return taken;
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

  // The strongly connected components of the graph (Tarjan's, without
  // recursion): each node's component's number. A node alone is in a
  // component only with an edge to itself, else it gets none.
  private static Dictionary<string, int> Components(Dictionary<string, List<string>> edges)
  {
    var index = new Dictionary<string, int>();
    var low = new Dictionary<string, int>();
    var onStack = new HashSet<string>();
    var stack = new Stack<string>();
    var component = new Dictionary<string, int>();
    var components = 0;
    foreach (var root in edges.Keys)
    {
      if (index.ContainsKey(root))
      {
        continue;
      }

      var work = new Stack<(string Node, int Next)>();
      work.Push((root, 0));
      index[root] = low[root] = index.Count;
      stack.Push(root);
      onStack.Add(root);
      while (work.Count > 0)
      {
        var (node, next) = work.Pop();
        var targets = edges.TryGetValue(node, out var found) ? found : [];
        if (next < targets.Count)
        {
          work.Push((node, next + 1));
          var target = targets[next];
          if (!index.ContainsKey(target))
          {
            index[target] = low[target] = index.Count;
            stack.Push(target);
            onStack.Add(target);
            work.Push((target, 0));
          }
          else if (onStack.Contains(target))
          {
            low[node] = Math.Min(low[node], index[target]);
          }

          continue;
        }

        if (work.Count > 0)
        {
          var parent = work.Peek().Node;
          low[parent] = Math.Min(low[parent], low[node]);
        }

        if (low[node] != index[node])
        {
          continue;
        }

        var members = new List<string>();
        string member;
        do
        {
          member = stack.Pop();
          onStack.Remove(member);
          members.Add(member);
        } while (member != node);

        if (members.Count > 1 || targets.Contains(node))
        {
          foreach (var m in members)
          {
            component[m] = components;
          }

          components++;
        }
      }
    }

    return component;
  }
}
