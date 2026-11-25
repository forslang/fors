namespace Fors.Tests;

// Any trait whose functions all have default bodies can be derived:
// `struct P: Show` is `impl Show for P {}`. A default that reads Self while
// compiling (std.reflect) is copied for each type it is derived for, by the
// trait's own module, so a library can write a derive in Fors.
public sealed class DerivedTraitTests : IDisposable
{
  private readonly string _folder = Directory.CreateTempSubdirectory("fors-derived-").FullName;

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  private static string Run(string source, string? path = null)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output, path: path);
    Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.File} {e.Span.Start.Line}:{e.Span.Start.Column} {e.MessageWithHint}")));
    return output.ToString();
  }

  internal const string Show = """
    use std.reflect
    use std.strings

    pub struct Hide {}

    # Text for any struct or enum.
    pub trait Show {
      fn show(value: Self): string {
        if reflect.kind(Self) == "struct" {
          reflect.fields(Self) >> for field {
            if field >> reflect.has(Hide) { continue }
            "{field.name}={value >> reflect.get(field)}"
          } -> parts
          "{reflect.name(Self)} \{{parts >> strings.join(", ")}}"
        } else {
          value >> reflect.each_case(Self, fn(c) {
            reflect.values(c) >> for v { "{value >> reflect.get(v)}" } -> parts
            "{c.name}<{parts >> strings.join("|")}>"
          })
        }
      }

      # Every field with a default back at it.
      fn reset(value: Self): Self {
        if reflect.kind(Self) == "struct" {
          reflect.make(Self, fn(field) {
            if reflect.has_default(field) { reflect.default(field) } else { value >> reflect.get(field) }
          })
        } else {
          value
        }
      }
    }

    """;

  private const string Uses = """
    struct User: Show { name: string, @Hide password: string, tries: int = 0 }
    enum Shape: Show { Dot, Circle(int), Rect(w: int, h: int) }
    User(name: "ada", password: "x", tries: 3) -> u
    u >> show >> print
    u >> reset >> print
    Rect(w: 2, h: 3) >> show >> print
    Circle(5) >> show >> print
    Dot >> show >> print
    Dot >> reset >> print
    """;

  private const string Expected = """
    User {name=ada, tries=3}
    User(name: "ada", password: "x", tries: 0)
    Rect<2|3>
    Circle<5>
    Dot<>
    Dot

    """;

  [Fact]
  public void ATraitOfTheFile_IsDerivedThroughItsDefaults()
  {
    Assert.Equal(Expected, Run(Show.Replace("pub ", "") + Uses));
  }

  [Fact]
  public void AModulesTrait_IsDerivedForTheProgramsTypes()
  {
    File.WriteAllText(Path.Combine(_folder, "fors.project"), "Project(name: \"d\")");
    File.WriteAllText(Path.Combine(_folder, "show.fors"), Show);
    var main = Path.Combine(_folder, "main.fors");

    Assert.Equal(Expected, Run("use show.{Show, Hide, show, reset}\n" + Uses, main));
  }

  [Theory]
  [InlineData("trait Size { fn size(v: Self): int }\nstruct P: Size { x: int }",
    "Size can't be derived for P: 'size' has no default body")]
  [InlineData("use std.reflect\ntrait Make { fn made(v: Self): Self { reflect.make(Self, fn(f) { reflect.default(f) }) } }\nenum E: Make { A }",
    "std.reflect.make takes a struct's type or a case from std.reflect.cases, found E")]
  [InlineData("trait T { fn t(v: Self): int { 1 } }\nstruct Box[X]: T { x: X }",
    "T can't be derived for 'Box', which takes type parameters (yet)")]
  public void AWrongDerive_IsReported(string source, string message)
  {
    var errors = Pipeline.Compile(source).Diagnostics.Select(d => d.Message).ToList();

    Assert.Contains(message, errors);
  }
}
