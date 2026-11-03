using System.Text;

namespace Fors.Tests;

// read_file on real files in a fresh temporary folder, which is removed
// afterwards. The tests give absolute paths: a relative one is resolved
// against the current folder, which belongs to the whole test process, so
// no test changes it. Paths go into Fors strings with forward slashes,
// which Windows accepts too, so they stay valid once strings have escape
// sequences.
public sealed class ReadFileTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-tests-{Guid.NewGuid():N}");

  public ReadFileTests()
  {
    Directory.CreateDirectory(_folder);
  }

  public void Dispose()
  {
    foreach (var file in Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories))
    {
      if (!OperatingSystem.IsWindows())
      {
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
      }
    }

    Directory.Delete(_folder, recursive: true);
  }

  private string InFolder(string name) => Path.Combine(_folder, name).Replace('\\', '/');

  private string WriteFile(string name, string text, Encoding? encoding = null)
  {
    var path = InFolder(name);
    File.WriteAllText(path, text, encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    return path;
  }

  private static (string Output, IReadOnlyList<Diagnostic> Diagnostics) RunWithDiagnostics(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output);
    return (output.ToString(), diagnostics);
  }

  private static string Run(string source)
  {
    var (output, diagnostics) = RunWithDiagnostics(source);
    Assert.Empty(diagnostics);
    return output;
  }

  private static Diagnostic RunError(string source) =>
    Assert.Single(RunWithDiagnostics(source).Diagnostics);

  // The text is written with write, which adds nothing, so the output is
  // exactly what read_file returned.
  private static string Read(string path) => Run($"\"{path}\" >> std.io.read_file >> write");

  [Fact]
  public void ReadFile_ReturnsTheWholeText()
  {
    var path = WriteFile("input.txt", "1721\n979\n366\n");

    Assert.Equal("1721\n979\n366\n", Read(path));
  }

  // Splitting into lines is left to the program, so every line ending
  // comes back as it is in the file.
  [Theory]
  [InlineData("a\r\nb\r\n")]
  [InlineData("a\rb")]
  [InlineData("no newline at the end")]
  [InlineData("\n\n\n")]
  [InlineData("  spaces and\ttabs  ")]
  public void ReadFile_KeepsTheTextExactly(string text)
  {
    Assert.Equal(text, Read(WriteFile("input.txt", text)));
  }

  [Theory]
  [InlineData("räksmörgås")]
  [InlineData("👋 hej")]
  [InlineData("日本語")]
  public void ReadFile_DecodesUtf8(string text)
  {
    Assert.Equal(text, Read(WriteFile("input.txt", text)));
  }

  // A byte order mark is not part of the text.
  [Fact]
  public void ReadFile_SkipsAByteOrderMark()
  {
    var path = WriteFile("bom.txt", "hé", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

    Assert.Equal("2\n", Run($"\"{path}\" >> std.io.read_file >> length >> print"));
  }

  [Fact]
  public void AnEmptyFile_IsAnEmptyString()
  {
    var path = WriteFile("empty.txt", "");

    Assert.Equal("true\n", Run($"((\"{path}\" >> std.io.read_file) == \"\") >> print"));
  }

  [Fact]
  public void TheText_IsAnOrdinaryString()
  {
    var path = WriteFile("input.txt", "ab");

    Assert.Equal("[\"a\", \"b\"]\n", Run($"\"{path}\" >> std.io.read_file >> std.strings.chars >> print"));
    Assert.Equal("ab!\n", Run($"std.io.read_file(\"{path}\") ++ \"!\" >> print"));
  }

  // A puzzle input as Advent of Code gives it: columns lined up with
  // spaces, a line break at the end, possibly Windows line endings.
  [Theory]
  [InlineData("3   4\n4   3\n2   5\n")]
  [InlineData("3   4\r\n4   3\r\n2   5\r\n")]
  [InlineData("  3 4\n4\t3  \n2     5")]
  public void PuzzleInput_ReadsAsLinesOfNumbers(string text)
  {
    var path = WriteFile("input.txt", text);
    var source = $"\"{path}\" >> std.io.read_file >> std.strings.lines >> for line {{ line >> std.strings.words >> for n {{ n >> int }} }} >> print";

    Assert.Equal("[[3, 4], [4, 3], [2, 5]]\n", Run(source));
  }

  // Groups separated by blank lines, another common puzzle shape, split
  // with an escaped separator.
  [Fact]
  public void PuzzleInput_SplitsIntoBlankLineSeparatedGroups()
  {
    var path = WriteFile("input.txt", "1000\n2000\n\n4000\n\n5000\n6000\n");
    var source =
      $"\"{path}\" >> std.io.read_file >> std.strings.split(\"\\n\\n\") >> for group {{ group >> std.strings.lines >> for n {{ n >> int }} }} >> print";

    Assert.Equal("[[1000, 2000], [4000], [5000, 6000]]\n", Run(source));
  }

  // Splitting a Windows file at \n leaves a \r on every line; printed in a
  // list it shows as \r instead of disappearing.
  [Fact]
  public void CarriageReturnsLeftBySplit_ShowWhenPrinted()
  {
    var path = WriteFile("input.txt", "3\r\n4\r\n");

    Assert.Equal("[\"3\\r\", \"4\\r\", \"\"]\n", Run($"\"{path}\" >> std.io.read_file >> std.strings.split(\"\\n\") >> print"));
  }

  [Fact]
  public void ARelativePath_IsResolvedAgainstTheCurrentFolder()
  {
    var path = WriteFile("relative.txt", "found it");
    var relative = Path.GetRelativePath(Environment.CurrentDirectory, path).Replace('\\', '/');
    Assert.False(Path.IsPathRooted(relative), "the temporary folder should be reachable by a relative path");

    Assert.Equal("found it", Read(relative));
  }

  [Fact]
  public void AMissingFile_IsNotFound()
  {
    var path = InFolder("missing.txt");

    Assert.Equal($"\"{path}\" not found", RunError($"\"{path}\" >> std.io.read_file").Message);
  }

  [Fact]
  public void AMissingFolder_IsNotFound()
  {
    var path = InFolder("no-such-folder/input.txt");

    Assert.Equal($"\"{path}\" not found", RunError($"\"{path}\" >> std.io.read_file").Message);
  }

  [Fact]
  public void AFolder_IsNotAFile()
  {
    var path = InFolder("day01");
    Directory.CreateDirectory(path);

    Assert.Equal($"\"{path}\" is a directory, not a file", RunError($"\"{path}\" >> std.io.read_file").Message);
  }

  [Fact]
  public void AnEmptyPath_IsInvalid()
  {
    Assert.Equal("can't read \"\": invalid path", RunError("\"\" >> std.io.read_file").Message);
  }

  // Only where file permissions can be taken away, and not when running
  // as root, who can read the file anyway.
  [Fact]
  public void AnUnreadableFile_IsPermissionDenied()
  {
    if (OperatingSystem.IsWindows())
    {
      return;
    }

    var path = WriteFile("locked.txt", "secret");
    File.SetUnixFileMode(path, UnixFileMode.None);
    if (CanRead(path))
    {
      return;
    }

    Assert.Equal($"can't read \"{path}\": permission denied", RunError($"\"{path}\" >> std.io.read_file").Message);
  }

  private static bool CanRead(string path)
  {
    try
    {
      File.ReadAllText(path);
      return true;
    }
    catch (UnauthorizedAccessException)
    {
      return false;
    }
  }

  // The error points at the call, like every built-in's.
  [Fact]
  public void TheError_IsReportedAtTheCall()
  {
    var path = InFolder("missing.txt");
    var source = $"1 -> x\n\"{path}\" >> std.io.read_file -> text";

    var error = RunError(source);

    Assert.Equal(2, error.Span.Start.Line);
    Assert.Equal($"\"{path}\" >> std.io.read_file", source[error.Span.Start.Index..error.Span.End.Index]);
  }

  // A runtime error stops the program, and what was printed before it
  // stays.
  [Fact]
  public void AnError_StopsTheProgram()
  {
    var path = InFolder("missing.txt");

    var (output, diagnostics) = RunWithDiagnostics($"\"before\" >> print\n\"{path}\" >> std.io.read_file\n\"after\" >> print");

    Assert.Equal("before\n", output);
    Assert.Single(diagnostics);
  }

  [Theory]
  [InlineData("5 >> std.io.read_file", "expected string, found int")]
  [InlineData("none >> std.io.read_file", "expected string, found none")]
  [InlineData("std.io.read_file()", "'std.io.read_file' takes 1 argument, got 0")]
  [InlineData("\"a\" >> std.io.read_file(\"b\")", "'std.io.read_file' takes 1 argument, got 2")]
  public void TheWrongArguments_AreARuntimeError(string source, string message)
  {
    Assert.Equal(message, RunError(source).Message);
  }

  [Fact]
  public void ReadFile_IsAValueLikeEveryBuiltin()
  {
    var path = WriteFile("input.txt", "via a variable");

    Assert.Equal("<native fn std.io.read_file>\n", Run("std.io.read_file >> print"));
    Assert.Equal("via a variable", Run($"std.io.read_file -> load\n\"{path}\" >> load >> write"));
  }

  // These natives have one shape, so the type checker knows what they take
  // and reports anything else at the argument before the program runs.
  [Theory]
  [InlineData("[\"input.txt\"] >> std.io.read_file", "expected string, found [string]", "[\"input.txt\"]")]
  public void ReadFile_WithTheWrongArgumentType_IsACompileError(string source, string message, string covered)
  {
    var output = new StringWriter { NewLine = "\n" };
    var error = Assert.Single(Pipeline.Run(source, output));

    Assert.Equal(message, error.Message);
    Assert.Equal(covered, source[error.Span.Start.Index..error.Span.End.Index]);
    Assert.Equal("", output.ToString());
  }
}
