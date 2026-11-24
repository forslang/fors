using System.Text;

namespace Fors.Tests;

// Hot reload: a running program takes new function and lambda bodies (and
// new functions) without losing its state; anything else asks for a
// restart, and a version that doesn't compile leaves the old one running.
public sealed class HotReloadTests : IDisposable
{
  private readonly string _folder = Directory.CreateTempSubdirectory("fors-hot-").FullName;

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  // Counts up, a round every 10 ms, until `done` says so; what it prints
  // comes from `show`, a lambda kept in a global, and a closure `make`
  // gave.
  private const string Program = """
    use std.time.durations

    fn show(n: int): string { "a{n}" }
    fn done(n: int): bool { false }
    fn make(): fn(int): string { fn(n) { "c{n}" } }
    fn(n: int): string { "l{n}" } -> label
    make() -> closure

    0 -> mut i
    while true {
      "{i >> show} {i >> label} {i >> closure}" >> print
      if i >> done { 0 >> exit }
      durations.milliseconds(10) >> durations.sleep
      i + 1 => i
    }
    """;

  private sealed class Output : TextWriter
  {
    private readonly StringBuilder _text = new();

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value)
    {
      lock (_text)
      {
        _text.Append(value);
      }
    }

    public string Text
    {
      get
      {
        lock (_text)
        {
          return _text.ToString();
        }
      }
    }

    public void WaitFor(string part)
    {
      var until = DateTime.UtcNow.AddSeconds(30);
      while (!Text.Contains(part, StringComparison.Ordinal))
      {
        Assert.True(DateTime.UtcNow < until, $"never printed {part}:\n{Text}");
        Thread.Sleep(5);
      }
    }
  }

  private (HotProgram Program, Output Output, Thread Thread) Start(string source)
  {
    var path = Path.Combine(_folder, "main.fors");
    File.WriteAllText(path, source);
    var program = HotProgram.Compile(source, path, out var diagnostics, out _);
    Assert.True(program is not null, string.Join("\n", diagnostics.Select(d => d.Message)));
    var output = new Output { NewLine = "\n" };
    var thread = new Thread(() => program.Run(output), 16 * 1024 * 1024) { IsBackground = true };
    thread.Start();
    return (program, output, thread);
  }

  private static void End(HotProgram program, Thread thread)
  {
    var result = program.Reload(Program.Replace("fn done(n: int): bool { false }", "fn done(n: int): bool { true }"));
    Assert.True(result.Applied);
    Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
  }

  [Fact]
  public void NewBodies_RunWhereTheProgramIs()
  {
    var (program, output, thread) = Start(Program);
    output.WaitFor("a2 l2 c2");

    var result = program.Reload(Program
      .Replace("\"a{n}\"", "\"b{n}\"").Replace("\"l{n}\"", "\"m{n}\"").Replace("\"c{n}\"", "\"d{n}\""));

    Assert.True(result.Applied, result.Restart);
    Assert.Equal(3, result.Changed);
    output.WaitFor(" m");
    var after = output.Text.Split('\n').SkipWhile(l => !l.StartsWith('b')).First();
    Assert.Matches(@"^b(\d+) m\1 d\1$", after);
    // the count went on
    Assert.NotEqual("b0 m0 d0", after);
    End(program, thread);
  }

  [Fact]
  public void AFunctionAdded_CanBeCalled()
  {
    var (program, output, thread) = Start(Program);
    output.WaitFor("a1");

    var result = program.Reload(Program
      .Replace("fn show(n: int): string { \"a{n}\" }",
        "fn twice(n: int): int { n * 2 }\nfn show(n: int): string { \"t{n >> twice}\" }"));

    Assert.True(result.Applied, result.Restart);
    output.WaitFor("t");
    End(program, thread);
  }

  [Theory]
  [InlineData("0 -> mut i", "5 -> mut i", "the top-level code in main.fors changed")]
  [InlineData("fn show(", "struct P { x: int }\nfn show(", "struct P in main.fors is new")]
  [InlineData("use std.time.durations", "use std.time.durations\nuse std.strings", "the uses in main.fors changed")]
  public void AChangeOutsideBodies_AsksForARestart(string from, string to, string restart)
  {
    var (program, output, thread) = Start(Program);
    output.WaitFor("a1");

    var result = program.Reload(Program.Replace(from, to));

    Assert.False(result.Applied);
    Assert.Equal(restart, result.Restart);
    End(program, thread);
  }

  [Fact]
  public void AVersionWithErrors_LeavesTheOldOneRunning()
  {
    var (program, output, thread) = Start(Program);
    output.WaitFor("a1");

    var result = program.Reload(Program.Replace("\"a{n}\"", "\"a{n}\" + 1"));

    Assert.False(result.Applied);
    Assert.Null(result.Restart);
    Assert.NotEmpty(result.Diagnostics);
    var printed = output.Text.Length;
    output.WaitFor("a" + (output.Text.Split('\n').Length + 2));
    Assert.True(output.Text.Length > printed);
    End(program, thread);
  }

  [Fact]
  public void SeveralReloads_KeepReachingTheClosures()
  {
    var (program, output, thread) = Start(Program);
    output.WaitFor("c1");

    Assert.True(program.Reload(Program.Replace("\"c{n}\"", "\"d{n}\"")).Applied);
    output.WaitFor(" d");
    Assert.True(program.Reload(Program.Replace("\"c{n}\"", "\"e{n}\"")).Applied);
    output.WaitFor(" e");
    End(program, thread);
  }

  [Fact]
  public void AModulesFunction_TakesANewBody()
  {
    File.WriteAllText(Path.Combine(_folder, "fors.project"), "Project(name: \"hot\")");
    File.WriteAllText(Path.Combine(_folder, "words.fors"), "pub fn word(): string { \"one\" }\n");
    var source = Program.Replace("use std.time.durations", "use std.time.durations\nuse words")
      .Replace("\"a{n}\"", "\"{words.word()}{n}\"");
    var (program, output, thread) = Start(source);
    output.WaitFor("one1");

    File.WriteAllText(Path.Combine(_folder, "words.fors"), "pub fn word(): string { \"two\" }\n");
    Assert.True(program.Reload(source).Applied);
    output.WaitFor("two");

    Assert.True(program.Reload(source.Replace("fn done(n: int): bool { false }", "fn done(n: int): bool { true }"))
      .Applied);
    Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
  }
}
