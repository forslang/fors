using Fors.Parsing;
using Fors.Syntax;

namespace Fors;

// `struct ArticleView { ..Article without(md_content), author: Author? }`:
// another struct's fields copied in where the `..` stands, all but those
// left out. It happens before the program is checked (and before a derive
// is written, which then sees ordinary fields), so nothing later knows
// about it: the view simply has those fields.
//
// A field copied from another module keeps its type, written as this file
// can write it: the standard library's types by their full path, a
// module's by the name this file's `use` gives it. A type this file can't
// name is an error at the `..`, asking for the `use`.
public static partial class Pipeline
{
  private static readonly HashSet<string> BuiltinTypeNames =
    ["int", "float", "string", "bool", "none", "range", "bytes", "unknown", "never", "handle", "Set", "Self"];

  // The file with its structs' embeds turned into fields; `loaded` are the
  // modules loaded before it, theirs already turned. Its derive is written
  // then (ExpandNamespaceUses leaves a file with embeds to this).
  internal static ParseResult ExpandEmbeds(ParseResult parsed, IReadOnlyList<LoadedModule> loaded)
  {
    var program = parsed.Program;
    if (!program.Structs.Any(s => s.Embeds.Count > 0))
    {
      return parsed;
    }

    var diagnostics = new List<Diagnostic>();
    var names = UsedPaths(program.Uses);
    var modules = new Dictionary<string, LoadedModule>();
    foreach (var module in loaded)
    {
      modules.TryAdd(module.Path, module);
    }

    var own = program.Structs.GroupBy(s => s.Name).ToDictionary(g => g.Key, g => g.First());
    var done = new Dictionary<string, StructDeclaration>();
    var expanding = new HashSet<string>();
    // where a fix adding a `use` writes it: before the first one, or the code
    var firstUse = program.Uses.OrderBy(u => u.Span.Start.Index).FirstOrDefault();
    var insertAt = Span.Empty(firstUse?.Span.Start
                              ?? (parsed.Tokens.Count > 0 ? parsed.Tokens[0].Span.Start : new Position(0, 1, 1)));

    StructDeclaration Expand(StructDeclaration declaration)
    {
      if (declaration.Embeds.Count == 0)
      {
        return declaration;
      }

      if (done.TryGetValue(declaration.Name, out var finished))
      {
        return finished;
      }

      expanding.Add(declaration.Name);
      var fields = new List<FieldDeclaration>();
      var taken = declaration.Fields.ToDictionary(f => f.Name, _ => declaration.Name);
      for (var i = 0; i <= declaration.Fields.Count; i++)
      {
        foreach (var embed in declaration.Embeds.Where(e => e.Index == i))
        {
          foreach (var field in Embedded(embed))
          {
            if (taken.TryGetValue(field.Name, out var from))
            {
              diagnostics.Add(new Diagnostic(from == declaration.Name
                  ? $"{declaration.Name} declares '{field.Name}' itself, and {embed.Type.Name} has one too"
                  : $"'{field.Name}' comes from both {from} and {embed.Type.Name}", embed.Span,
                Hint: $"leave it out: ..{embed.Type.Name} without({field.Name})"));
              continue;
            }

            taken[field.Name] = embed.Type.Name;
            fields.Add(field);
          }
        }

        if (i < declaration.Fields.Count)
        {
          fields.Add(declaration.Fields[i]);
        }
      }

      expanding.Remove(declaration.Name);
      var expanded = declaration with { Fields = fields, Embeds = [], Copied = declaration.Embeds };
      done[declaration.Name] = expanded;
      return expanded;
    }

    // The fields one `..` brings, as this file writes their types.
    IEnumerable<FieldDeclaration> Embedded(EmbedDeclaration embed)
    {
      var written = embed.Type.Name;
      var full = ResolvedPath(written, names);
      StructDeclaration? source;
      LoadedModule? module = null;
      if (!full.Contains('.') && own.TryGetValue(full, out var local))
      {
        if (expanding.Contains(full))
        {
          diagnostics.Add(new Diagnostic($"'{full}' copies in its own fields", embed.Type.Span,
            Hint: "a struct can't hold itself; copy in the fields of another"));
          return [];
        }

        source = Expand(local);
      }
      else
      {
        var dot = full.LastIndexOf('.');
        if (dot < 0 || !modules.TryGetValue(full[..dot], out module))
        {
          diagnostics.Add(new Diagnostic($"unknown struct '{written}'", embed.Type.Span));
          return [];
        }

        var name = full[(dot + 1)..];
        source = module.Parsed.Program.Structs.FirstOrDefault(s => s.Name == name);
        if (source is null)
        {
          diagnostics.Add(new Diagnostic(
            module.Parsed.Program.Enums.Any(e => e.Name == name)
              ? $"'{written}' is an enum: only a struct's fields can be copied in"
              : $"unknown struct '{written}'", embed.Type.Span));
          return [];
        }

        if (!source.IsPublic)
        {
          diagnostics.Add(new Diagnostic($"'{name}' is private in {module.Path}", embed.Type.Span,
            Hint: $"mark it 'pub' in {module.Path}"));
          return [];
        }
      }

      var arguments = embed.Type.Arguments ?? [];
      if (arguments.Count != source.TypeParameters.Count)
      {
        diagnostics.Add(new Diagnostic(source.TypeParameters.Count == 0
          ? $"'{source.Name}' takes no type arguments"
          : $"'{source.Name}' takes {source.TypeParameters.Count} type argument{(source.TypeParameters.Count == 1 ? "" : "s")}: "
            + $"{source.Name}[{string.Join(", ", source.TypeParameters.Select(p => p.Name))}]", embed.Type.Span));
        return [];
      }

      foreach (var left in embed.Without.Where(w => source.Fields.All(f => f.Name != w.Text)))
      {
        diagnostics.Add(new Diagnostic($"{source.Name} has no field '{left.Text}' to leave out", left.Span));
      }

      var parameters = source.TypeParameters.Select((p, i) => (p.Name, arguments[i]))
        .ToDictionary(p => p.Name, p => p.Item2);
      var sourceNames = module is null ? names : UsedPaths(module.Parsed.Program.Uses);
      var copied = new List<FieldDeclaration>();
      foreach (var field in source.Fields.Where(f => embed.Without.All(w => w.Text != f.Name)))
      {
        if (Rewritten(field.Type, embed, source, module, parameters, sourceNames) is { } type)
        {
          copied.Add(field with { Type = type });
        }
      }

      return copied;
    }

    // A copied field's type, its names as this file writes them; null (and
    // reported) when this file can't name one of them.
    TypeNode? Rewritten(TypeNode type, EmbedDeclaration embed, StructDeclaration source, LoadedModule? module,
      Dictionary<string, TypeNode> parameters, Dictionary<string, string> sourceNames)
    {
      TypeNode? Go(TypeNode node)
      {
        switch (node)
        {
          case NamedType named:
          {
            if (named.Arguments is null && parameters.TryGetValue(named.Name, out var argument))
            {
              return argument;
            }

            List<TypeNode>? arguments = null;
            if (named.Arguments is { } written)
            {
              arguments = [];
              foreach (var each in written)
              {
                if (Go(each) is not { } one)
                {
                  return null;
                }

                arguments.Add(one);
              }
            }

            var name = module is null ? named.Name : Visible(named.Name);
            return name is null ? null : named with { Name = name, Arguments = arguments };
          }
          case ListType list:
            return Go(list.Element) is { } element ? list with { Element = element } : null;
          case MapType map:
            return Go(map.Key) is { } key && Go(map.Value) is { } value ? map with { Key = key, Value = value } : null;
          case OptionalType optional:
            return Go(optional.Inner) is { } inner ? optional with { Inner = inner } : null;
          case TupleType tuple:
          {
            var elements = tuple.Elements.Select(Go).ToList();
            return elements.All(e => e is not null) ? tuple with { Elements = [.. elements!] } : null;
          }
          case FunctionType function:
          {
            var parameterTypes = function.Parameters.Select(Go).ToList();
            var returnType = function.ReturnType is null ? null : Go(function.ReturnType);
            return parameterTypes.All(p => p is not null) && (function.ReturnType is null || returnType is not null)
              ? function with { Parameters = [.. parameterTypes!], ReturnType = returnType }
              : null;
          }
          default:
            return node;
        }
      }

      // A name the source module writes, as this file writes it.
      string? Visible(string name)
      {
        if (BuiltinTypeNames.Contains(name))
        {
          return name;
        }

        var sourceProgram = module!.Parsed.Program;
        string full;
        if (!name.Contains('.') && (sourceProgram.Structs.Any(s => s.Name == name)
                                    || sourceProgram.Enums.Any(e => e.Name == name)
                                    || sourceProgram.TypeAliases.Any(a => a.Name == name)))
        {
          var isPublic = sourceProgram.Structs.FirstOrDefault(s => s.Name == name)?.IsPublic
                         ?? sourceProgram.Enums.FirstOrDefault(e => e.Name == name)?.IsPublic
                         ?? sourceProgram.TypeAliases.First(a => a.Name == name).IsPublic;
          if (!isPublic)
          {
            diagnostics.Add(new Diagnostic(
              $"{source.Name}'s fields use '{name}', which is private in {module.Path}", embed.Span,
              Hint: $"mark it 'pub' in {module.Path}"));
            return null;
          }

          full = $"{module.Path}.{name}";
        }
        else
        {
          full = ResolvedPath(name, sourceNames);
          if (full == name && !name.StartsWith(Runtime.Modules.Root + ".", StringComparison.Ordinal))
          {
            // the prelude's (Result) or not a type at all: the checker says
            return name;
          }
        }

        if (full.StartsWith(Runtime.Modules.Root + ".", StringComparison.Ordinal))
        {
          return full;
        }

        if (names.FirstOrDefault(n => n.Value == full).Key is { } brought)
        {
          return brought;
        }

        var dot = full.LastIndexOf('.');
        if (names.FirstOrDefault(n => n.Value == full[..dot]).Key is { } alias)
        {
          return $"{alias}.{full[(dot + 1)..]}";
        }

        diagnostics.Add(new Diagnostic(
          $"{source.Name}'s fields use '{full[(dot + 1)..]}', which this file can't name", embed.Span,
          Hint: $"add 'use {full}'",
          Fixes: [new DiagnosticFix($"Add 'use {full}'", [new TextChange(insertAt, $"use {full}\n")])]));
        return null;
      }

      return Go(type);
    }

    var structs = program.Structs.Select(Expand).ToList();
    return DeriveJsonable(parsed with
    {
      Program = program with { Structs = structs },
      Diagnostics = [.. parsed.Diagnostics, .. diagnostics],
    });
  }
}
