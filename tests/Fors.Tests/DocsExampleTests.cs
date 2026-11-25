using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Fors.Tests;

// The docs' examples run. In the guide's pages (not the generated
// reference), a ```fors block followed by a ```text title="Output" block is
// run and must print exactly that; any other ```fors block must compile;
// a block whose fence says `fragment` (part of a program) is left alone.
public sealed partial class DocsExampleTests
{
  private static string DocsFolder([CallerFilePath] string thisFile = "") =>
    Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "docs", "src", "content", "docs"));

  private sealed record Block(string Language, string Meta, string Code, int Line);

  [GeneratedRegex(@"^```(\w*)\s*(.*)$")]
  private static partial Regex Fence();

  private static List<Block> Blocks(string file)
  {
    var lines = File.ReadAllText(file).ReplaceLineEndings("\n").Split('\n');
    var blocks = new List<Block>();
    for (var i = 0; i < lines.Length; i++)
    {
      if (Fence().Match(lines[i]) is not { Success: true } open)
      {
        continue;
      }

      var start = i;
      var code = new List<string>();
      for (i++; i < lines.Length && lines[i].TrimEnd() != "```"; i++)
      {
        code.Add(lines[i]);
      }

      blocks.Add(new Block(open.Groups[1].Value, open.Groups[2].Value, string.Join('\n', code), start + 1));
    }

    return blocks;
  }

  // Each page's fors blocks, with the output block after it (or null).
  public static TheoryData<string, int, string?> Examples()
  {
    var data = new TheoryData<string, int, string?>();
    var folder = DocsFolder();
    foreach (var file in Directory.EnumerateFiles(folder, "*.md*", SearchOption.AllDirectories)
               .Where(f => !f.Replace('\\', '/').Contains("/reference/std/"))
               .Order(StringComparer.Ordinal))
    {
      var blocks = Blocks(file);
      var relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
      for (var i = 0; i < blocks.Count; i++)
      {
        if (blocks[i].Language != "fors" || blocks[i].Meta.Contains("fragment"))
        {
          continue;
        }

        var next = i + 1 < blocks.Count && blocks[i + 1].Meta.Contains("title=\"Output\"")
                   && IsRightAfter(file, blocks[i], blocks[i + 1])
          ? blocks[i + 1].Code
          : null;
        data.Add(relative, blocks[i].Line, next);
      }
    }

    return data;
  }

  // Whether only blank lines stand between the two blocks.
  private static bool IsRightAfter(string file, Block first, Block second)
  {
    var lines = File.ReadAllText(file).ReplaceLineEndings("\n").Split('\n');
    var end = first.Line + first.Code.Split('\n').Length; // the closing fence (0-based index)
    return lines[(end + 1)..(second.Line - 1)].All(l => l.Trim() == "");
  }

  [Theory]
  [MemberData(nameof(Examples))]
  public void AnExample_RunsAsItSays(string page, int line, string? expected)
  {
    var block = Blocks(Path.Combine(DocsFolder(), page)).Single(b => b.Line == line);
    var output = new StringWriter { NewLine = "\n" };
    var errors = expected is null
      ? Pipeline.Compile(block.Code).Diagnostics
      : Pipeline.Run(block.Code, output);

    Assert.True(errors.Count == 0,
      $"{page}:{line}: {string.Join("\n", errors.Select(e => $"{e.Span.Start.Line}:{e.Span.Start.Column} {e.MessageWithHint}"))}");
    if (expected is not null)
    {
      Assert.Equal(expected.TrimEnd('\n'), output.ToString().TrimEnd('\n'));
    }
  }

  [Fact]
  public void TheGuide_HasExamplesThatRun()
  {
    Assert.Contains(Examples(), row => row[2] is not null);
  }
}
