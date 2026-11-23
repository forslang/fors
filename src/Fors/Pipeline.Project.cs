using Fors.Checking;
using Fors.Syntax;

namespace Fors;

// The project file: `fors.project` makes its folder a project's root, and
// holds one `Project(…)` (the standard library's `Project` struct) written
// with values only, like Zig's `.zon` files: literals, lists, maps and
// struct literals, nothing that runs. The type checker checks the fields.
public static partial class Pipeline
{
  public const string ProjectFileName = "fors.project";

  // The project file for a source file: the nearest `fors.project` in its
  // folder or a folder above; null when there is none.
  public static string? FindProject(string sourcePath)
  {
    for (var folder = Path.GetDirectoryName(Path.GetFullPath(sourcePath));
         folder is not null;
         folder = Path.GetDirectoryName(folder))
    {
      var candidate = Path.Combine(folder, ProjectFileName);
      if (File.Exists(candidate))
      {
        return candidate;
      }
    }

    return null;
  }

  public static ProjectFile ReadProject(string source)
  {
    var parsed = Parse(source);
    if (parsed.Diagnostics.Count > 0)
    {
      return new ProjectFile(null, null, parsed.Diagnostics);
    }

    var bag = new DiagnosticBag();
    var program = parsed.Program;
    if (ProjectCall(program, bag) is not { } project)
    {
      return new ProjectFile(null, null, [.. bag]);
    }

    ReportCode(project, bag);
    if (bag.Any())
    {
      return new ProjectFile(null, null, [.. bag]);
    }

    // The standard library's structs, checked like a program's own; their
    // declarations are in another file, so errors keep only their own place.
    var checkedProgram = new ProgramNode([], [], [], program.Statements)
    {
      Structs = [.. StandardLibrary.Structs.Values],
    };
    new TypeChecker(checkedProgram, NativeDeclarations, bag).Check();
    if (bag.Any())
    {
      return new ProjectFile(null, null,
        [.. bag.Select(d => d with { Related = null }).OrderBy(d => d.Span.Start.Index)]);
    }

    var fields = (Dictionary<string, object?>)Evaluate(project)!;
    var name = fields.GetValueOrDefault("name") as string;
    var main = fields.GetValueOrDefault("main") as string;

    // The name names the built executable (build/debug/<name>), so it is a plain
    // word, as `fors new` wants: `../x` would build outside the folder.
    if (name is not null && !IsProjectName(name))
    {
      bag.Report($"'{name}' can't be a project's name: use letters, digits, '_' and '-', starting with a letter",
        FieldSpan(project, "name"));
    }

    if (main is "")
    {
      bag.Report("the main file can't be empty: leave main out for main.fors", FieldSpan(project, "main"));
    }

    if (bag.Any())
    {
      return new ProjectFile(null, null, [.. bag]);
    }

    return new ProjectFile(name, fields.GetValueOrDefault("version") as string, [])
    {
      Main = main,
    };
  }

  // A project's name: letters, digits, '_' and '-', starting with a letter.
  public static bool IsProjectName(string name) =>
    name.Length > 0 && char.IsAsciiLetter(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

  private static Span FieldSpan(CallExpression project, string field) =>
    project.Arguments.OfType<NamedArgumentExpression>().FirstOrDefault(a => a.Name == field)?.Value.Span
    ?? project.Span;

  // The file's one statement, a `Project(…)`.
  private static CallExpression? ProjectCall(ProgramNode program, DiagnosticBag bag)
  {
    var declarations = program.Uses.Select(u => u.Span)
      .Concat(program.Functions.Select(f => f.Span))
      .Concat(program.NativeFunctions.Select(f => f.Span))
      .Concat(program.Structs.Select(s => s.Span))
      .Concat(program.Enums.Select(e => e.Span))
      .Concat(program.Traits.Select(t => t.Span))
      .Concat(program.Impls.Select(i => i.Span))
      .Concat(program.TypeAliases.Select(a => a.Span))
      .OrderBy(s => s.Start.Index)
      .ToList();
    if (declarations.Count > 0)
    {
      bag.Report("a project file holds only a Project(…)", declarations[0]);
      return null;
    }

    switch (program.Statements)
    {
      case [ExpressionStatement { Expression: CallExpression { Callee: NameExpression { Name: "Project" } } call }]:
        return call;
      case []:
        bag.Report("a project file holds a Project(…), such as Project(name: \"my_project\")",
          Span.Empty(new Position(0, 1, 1)));
        return null;
      case [var other]:
        bag.Report("a project file holds a Project(…), such as Project(name: \"my_project\")", other.Span);
        return null;
      default:
        bag.Report("a project file holds one Project(…) and nothing else", program.Statements[1].Span);
        return null;
    }
  }

  // Anything that isn't a value: names, calls other than a struct literal,
  // operators, blocks and the rest.
  private static void ReportCode(Expression expression, DiagnosticBag bag)
  {
    switch (expression)
    {
      case IntLiteralExpression or FloatLiteralExpression or StringLiteralExpression or BoolLiteralExpression
        or NoneLiteralExpression:
      case UnaryExpression { Operator: UnaryOperator.Negate, Operand: IntLiteralExpression or FloatLiteralExpression }:
        return;
      case ParenthesizedExpression e:
        ReportCode(e.Inner, bag);
        return;
      case ListLiteralExpression e:
        foreach (var element in e.Elements)
        {
          ReportCode(element, bag);
        }

        return;
      case MapLiteralExpression e:
        foreach (var entry in e.Entries)
        {
          ReportCode(entry.Key, bag);
          ReportCode(entry.Value, bag);
        }

        return;
      case CallExpression { Callee: NameExpression { Name: var name } callee } e when char.IsUpper(name, 0):
        if (!StandardLibrary.Structs.ContainsKey(name))
        {
          bag.Report($"unknown struct '{name}'", callee.Span);
        }

        foreach (var argument in e.Arguments)
        {
          ReportCode(argument is NamedArgumentExpression named ? named.Value : argument, bag);
        }

        return;
      default:
        bag.Report("a project file holds only values (text, numbers, lists, maps and structs)", expression.Span);
        return;
    }
  }

  // A checked value as C# data: a struct as its fields by name, with the
  // defaults of those left out.
  private static object? Evaluate(Expression expression)
  {
    switch (expression)
    {
      case IntLiteralExpression e:
        return e.Value;
      case StringLiteralExpression e:
        return e.Value;
      case BoolLiteralExpression e:
        return e.Value;
      case UnaryExpression { Operand: IntLiteralExpression e }:
        return -e.Value;
      case FloatLiteralExpression e:
        return e.Value;
      case UnaryExpression { Operand: FloatLiteralExpression e }:
        return -e.Value;
      case ParenthesizedExpression e:
        return Evaluate(e.Inner);
      case ListLiteralExpression e:
        return e.Elements.Select(Evaluate).ToList();
      case MapLiteralExpression e:
        return e.Entries.ToDictionary(entry => Evaluate(entry.Key) ?? "", entry => Evaluate(entry.Value));
      case CallExpression { Callee: NameExpression { Name: var name } } e:
      {
        var fields = new Dictionary<string, object?>();
        if (StandardLibrary.Structs.GetValueOrDefault(name) is { } declaration)
        {
          foreach (var field in declaration.Fields.Where(f => f.Default is not null))
          {
            fields[field.Name] = Evaluate(field.Default!);
          }
        }

        foreach (var named in e.Arguments.OfType<NamedArgumentExpression>())
        {
          fields[named.Name] = Evaluate(named.Value);
        }

        return fields;
      }
      default:
        return null;
    }
  }
}
