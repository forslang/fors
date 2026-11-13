using System.Text;
using Fors.Cli;
using Fors.Cli.Commands;

namespace Fors.Tests;

// build and fmt never destroy a source file.
public sealed class SourceSafetyTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-tests-{Guid.NewGuid():N}");

  public SourceSafetyTests()
  {
    Directory.CreateDirectory(_folder);
  }

  public void Dispose()
  {
    Directory.Delete(_folder, recursive: true);
  }

  private static int Invoke(params string[] args)
  {
    var result = new ForsCommand().Parse(args);
    Assert.Empty(result.Errors);
    return result.Invoke();
  }

  [Theory]
  [InlineData("prog.fors", "prog.fors")]
  [InlineData("prog.fors", "other.fors")]
  [InlineData("prog.fors", "OTHER.FORS")]
  [InlineData("prog.fors", "fors.project")]
  public void Build_WontWriteOverASourceFile(string source, string output)
  {
    var path = Path.Combine(_folder, source);
    var target = Path.Combine(_folder, output);
    File.WriteAllText(path, "1 -> _x");
    if (target != path)
    {
      File.WriteAllText(target, "kept");
    }

    var before = File.ReadAllBytes(target);

    Assert.Equal(ExitCode.Failure, Invoke("build", path, "-o", target));
    Assert.Equal(before, File.ReadAllBytes(target));
  }

  [Fact]
  public void Fmt_LeavesAFileThatIsntUtf8_AsItWas()
  {
    var path = Path.Combine(_folder, "latin1.fors");
    byte[] bytes = [.. "# caf"u8, 0xE9, .. "\n1   >> print\n"u8];
    File.WriteAllBytes(path, bytes);

    Assert.Equal(ExitCode.Failure, Invoke("fmt", path));
    Assert.Equal(bytes, File.ReadAllBytes(path));
  }

  [Fact]
  public void Fmt_StillFormatsUtf8_WithAByteOrderMark()
  {
    var path = Path.Combine(_folder, "bom.fors");
    byte[] bytes = [.. Encoding.UTF8.Preamble, .. "# café\n1   >> print\n"u8];
    File.WriteAllBytes(path, bytes);

    Assert.Equal(ExitCode.Success, Invoke("fmt", path));
    Assert.Equal([.. Encoding.UTF8.Preamble, .. "# café\n1 >> print\n"u8], File.ReadAllBytes(path));
  }
}
