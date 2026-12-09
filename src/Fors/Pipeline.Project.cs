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

    var lib = fields.GetValueOrDefault("lib") as string ?? "lib.fors";
    if (lib is "")
    {
      bag.Report("the lib file can't be empty: leave lib out for lib.fors", FieldSpan(project, "lib"));
    }

    var dependencies = Dependencies(project, fields, bag);
    var programs = Programs(project, fields, name, bag);
    var envFiles = ((fields.GetValueOrDefault("env_files") as List<object?>) ?? [".env"]).OfType<string>().ToList();
    if (envFiles.Contains(""))
    {
      bag.Report("an env file can't be empty: name a file such as \".env\"", FieldSpan(project, "env_files"));
    }

    var runEnv = RunEnv(project, fields, bag);
    if (bag.Any())
    {
      return new ProjectFile(null, null, [.. bag]);
    }

    return new ProjectFile(name, fields.GetValueOrDefault("version") as string, [])
    {
      Main = main,
      Lib = lib,
      Dependencies = dependencies,
      Programs = programs,
      EnvFiles = envFiles,
      RunEnv = runEnv,
    };
  }

  // The values `fors run` sets, each under a name a variable can have.
  private static Dictionary<string, string> RunEnv(CallExpression project, Dictionary<string, object?> fields,
    DiagnosticBag bag)
  {
    var found = new Dictionary<string, string>(StringComparer.Ordinal);
    if (fields.GetValueOrDefault("run_env") is not Dictionary<object, object?> map)
    {
      return found;
    }

    var entries = project.Arguments.OfType<NamedArgumentExpression>()
      .FirstOrDefault(a => a.Name == "run_env")?.Value is MapLiteralExpression literal
      ? literal.Entries
      : [];
    foreach (var (key, value) in map)
    {
      var name = (string)key;
      if (!DotEnv.IsName(name))
      {
        var place = entries.FirstOrDefault(e => e.Key is StringLiteralExpression s && s.Value == name)?.Key.Span
                    ?? FieldSpan(project, "run_env");
        bag.Report($"'{name}' isn't a variable's name: letters, digits and '_', not starting with a digit", place);
        continue;
      }

      found[name] = value as string ?? "";
    }

    return found;
  }

  // The other programs, each checked: a name that can name a folder, not
  // the project's own (its main program is built under that), a file and
  // a target.
  private static List<ProgramInfo> Programs(CallExpression project, Dictionary<string, object?> fields,
    string? projectName, DiagnosticBag bag)
  {
    var found = new List<ProgramInfo>();
    if (fields.GetValueOrDefault("programs") is not Dictionary<object, object?> map)
    {
      return found;
    }

    var entries = project.Arguments.OfType<NamedArgumentExpression>()
      .FirstOrDefault(a => a.Name == "programs")?.Value is MapLiteralExpression literal
      ? literal.Entries
      : [];
    foreach (var (key, value) in map)
    {
      var name = (string)key;
      var entry = entries.FirstOrDefault(e => e.Key is StringLiteralExpression s && s.Value == name);
      var place = entry?.Key.Span ?? project.Span;
      var whole = entry?.Value.Span ?? place;
      var fieldsOf = value as Dictionary<string, object?> ?? [];
      var main = fieldsOf.GetValueOrDefault("main") as string ?? "";
      var target = fieldsOf.GetValueOrDefault("target") as string ?? "native";
      if (!IsProjectName(name))
      {
        bag.Report($"'{name}' can't be a program's name: use letters, digits, '_' and '-', starting with a letter",
          place);
      }
      else if (name == projectName)
      {
        bag.Report($"'{name}' is the project's own name, which its main program is built under", place,
          hint: "give the program another name");
      }
      else if (main is "")
      {
        bag.Report("a program's main file can't be empty", whole);
      }
      else if (target is not ("native" or "wasm"))
      {
        bag.Report($"'{target}' isn't a target", whole, hint: "write \"native\" or \"wasm\"");
      }
      else
      {
        found.Add(new ProgramInfo(name, main, target));
      }
    }

    return found;
  }

  // The folder a project's program is built into, in a configuration.
  public static string ProgramFolder(string root, string configuration, string name) =>
    Path.Combine(root, "build", configuration, name);

  // The dependencies, each checked: a name `use pkg.<name>` can write, and
  // either a Git repository at a version or a folder.
  private static List<DependencyInfo> Dependencies(CallExpression project, Dictionary<string, object?> fields,
    DiagnosticBag bag)
  {
    var found = new List<DependencyInfo>();
    if (fields.GetValueOrDefault("dependencies") is not Dictionary<object, object?> map)
    {
      return found;
    }

    var entries = project.Arguments.OfType<NamedArgumentExpression>()
      .FirstOrDefault(a => a.Name == "dependencies")?.Value is MapLiteralExpression literal
      ? literal.Entries
      : [];
    foreach (var (key, value) in map)
    {
      var name = (string)key;
      var entry = entries.FirstOrDefault(e => e.Key is StringLiteralExpression s && s.Value == name);
      var place = entry?.Key.Span ?? project.Span;
      var fieldsOf = value as Dictionary<string, object?> ?? [];
      var git = fieldsOf.GetValueOrDefault("git") as string;
      var version = fieldsOf.GetValueOrDefault("version") as string;
      var path = fieldsOf.GetValueOrDefault("path") as string;
      var whole = entry?.Value.Span ?? place;
      if (!IsPackageName(name))
      {
        bag.Report($"'{name}' can't be a package's name", place,
          hint: "code uses it as 'use pkg.<name>', so letters, digits and '_', starting with a letter");
      }
      else if (git is not null && path is not null)
      {
        bag.Report("a dependency comes from git or from a path, not both", whole);
      }
      else if (git is null && path is null)
      {
        bag.Report("a dependency needs git: or path:", whole,
          hint: "Dependency(git: \"https://…\", version: \"1.0.0\") or Dependency(path: \"../png\")");
      }
      else if (git is not null && version is null)
      {
        bag.Report("a git dependency needs a version", whole, hint: "add version: \"1.0.0\", the tag to use");
      }
      else if (version is not null && PackageVersion.Parse(version) is null)
      {
        bag.Report($"'{version}' isn't a version", whole, hint: "write it as 1.0.0");
      }
      else if (path is not null && version is not null)
      {
        bag.Report("a path dependency is used as it is, so it takes no version", whole);
      }
      else if (git is "" || path is "")
      {
        bag.Report("a dependency's git: or path: can't be empty", whole);
      }
      else
      {
        found.Add(new DependencyInfo(name, git, version, path));
      }
    }

    return found;
  }

  // A package's name, as `use pkg.<name>` writes it.
  public static bool IsPackageName(string name) =>
    name.Length > 0 && char.IsAsciiLetter(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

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
