using System.Text;

namespace Fors.Tests;

// std.io.files on real files in a fresh temporary folder, which is removed
// afterwards; std.io.console and std.paths too. The tests give absolute
// paths: a relative one is resolved against the current folder, which
// belongs to the whole test process, so no test changes it. Paths go into
// Fors strings with forward slashes, which Windows accepts too.
public sealed class FileTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-tests-{Guid.NewGuid():N}");

  public FileTests()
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

  private static (string Output, IReadOnlyList<Diagnostic> Diagnostics) RunWithDiagnostics(string source,
    TextWriter? debug = null, string input = "")
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output, debug: debug, input: new StringReader(input));
    return (output.ToString(), diagnostics);
  }

  private static string Run(string source)
  {
    var (output, diagnostics) = RunWithDiagnostics(source);
    Assert.Empty(diagnostics);
    return output;
  }

  // The text written with write, which adds nothing, so the output is
  // exactly what the file held.
  private static string Read(string path) =>
    Run($"use std.io.files\n\"{path}\" >> files.read >> match {{ Ok(text) {{ text >> write }} Err(e) {{ e >> print }} }}");

  // The value a program gives: what it prints.
  private static string Show(string expression) => Run($"use std.io.files\nuse std.paths\n{expression} >> print");

  // Reading

  [Fact]
  public void Read_GivesTheWholeText()
  {
    Assert.Equal("1721\n979\n366\n", Read(WriteFile("input.txt", "1721\n979\n366\n")));
  }

  // Splitting into lines is left to the program, so every line ending
  // comes back as it is in the file.
  [Theory]
  [InlineData("a\r\nb\r\n")]
  [InlineData("a\rb")]
  [InlineData("no newline at the end")]
  [InlineData("\n\n\n")]
  [InlineData("")]
  public void Read_KeepsTheTextExactly(string text)
  {
    Assert.Equal(text, Read(WriteFile("input.txt", text)));
  }

  [Theory]
  [InlineData("räksmörgås")]
  [InlineData("👋 hej")]
  [InlineData("日本語")]
  public void Read_DecodesUtf8(string text)
  {
    Assert.Equal(text, Read(WriteFile("input.txt", text)));
  }

  [Fact]
  public void Read_SkipsAByteOrderMark()
  {
    var path = WriteFile("bom.txt", "ab", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

    Assert.Equal("Ok(2)\n", Show($"\"{path}\" >> files.read ?>> length"));
  }

  [Theory]
  [InlineData("3   4\n4   3\n2   5\n")]
  [InlineData("3   4\r\n4   3\r\n2   5\r\n")]
  public void ReadLines_SplitsAtEveryLineEnding(string text)
  {
    var path = WriteFile("input.txt", text);

    Assert.Equal("Ok([\"3   4\", \"4   3\", \"2   5\"])\n", Show($"\"{path}\" >> files.read_lines"));
  }

  [Fact]
  public void APuzzleInput_ReadsAsLinesOfNumbers_WithAFallback()
  {
    var path = WriteFile("input.txt", "3   4\n4   3\n");
    var source = $"\"{path}\" >> files.read_lines ?? [] >> for line {{ line >> std.strings.ints }}";

    Assert.Equal("[[3, 4], [4, 3]]\n", Show(source));
  }

  [Fact]
  public void ARelativePath_IsResolvedAgainstTheCurrentFolder()
  {
    // in the current folder, since on Windows the temporary one may be on
    // another drive, which no relative path leads to
    var name = $"fors-relative-{Guid.NewGuid():N}.txt";
    var path = Path.Combine(Environment.CurrentDirectory, name);
    File.WriteAllText(path, "found it");
    try
    {
      Assert.Equal("found it", Read(name));
      Assert.Equal("found it", Read($"../{Path.GetFileName(Environment.CurrentDirectory)}/{name}"));
    }
    finally
    {
      File.Delete(path);
    }
  }

  // Failing, as a Result

  [Fact]
  public void AMissingFile_IsNotFound()
  {
    var path = InFolder("missing.txt");

    Assert.Equal($"Err(NotFound(path: \"{path}\"))\n", Show($"\"{path}\" >> files.read"));
  }

  [Fact]
  public void AMissingFolder_IsNotFound()
  {
    var path = InFolder("no-folder/input.txt");

    Assert.Equal($"Err(NotFound(path: \"{path}\"))\n", Show($"\"{path}\" >> files.read"));
  }

  [Fact]
  public void AFolder_IsNotAFile()
  {
    Assert.Equal($"Err(IsADirectory(path: \"{_folder.Replace('\\', '/')}\"))\n",
      Show($"\"{_folder.Replace('\\', '/')}\" >> files.read"));
  }

  [Fact]
  public void AnEmptyPath_IsNoPath()
  {
    Assert.Equal("Err(Other(path: \"\", message: \"it isn't a path\"))\n", Show("\"\" >> files.read"));
  }

  // Only where file permissions can be taken away, and not when running as
  // root, who can read the file anyway.
  [Fact]
  public void AnUnreadableFile_IsNotAllowed()
  {
    if (OperatingSystem.IsWindows())
    {
      return;
    }

    var path = WriteFile("locked.txt", "secret");
    File.SetUnixFileMode(path, UnixFileMode.None);
    try
    {
      File.ReadAllText(path);
      return;
    }
    catch (UnauthorizedAccessException)
    {
    }

    Assert.Equal($"Err(NotAllowed(path: \"{path}\"))\n", Show($"\"{path}\" >> files.read"));
  }

  [Theory]
  [InlineData("NotFound(path: \"a.txt\")", "\"a.txt\" not found")]
  [InlineData("NotAllowed(path: \"a.txt\")", "\"a.txt\" can't be used: permission denied")]
  [InlineData("IsADirectory(path: \"data\")", "\"data\" is a folder, not a file")]
  [InlineData("NotADirectory(path: \"a.txt\")", "\"a.txt\" is a file, not a folder")]
  [InlineData("AlreadyExists(path: \"a.txt\")", "\"a.txt\" exists already")]
  [InlineData("Other(path: \"a.txt\", message: \"disk full\")", "\"a.txt\" can't be used: disk full")]
  public void AnError_DescribesItself(string error, string sentence)
  {
    Assert.Equal(sentence + "\n", Show($"files.{error} >> files.describe"));
  }

  // `?` passes a failure on from a function that gives a Result too.
  [Fact]
  public void QuestionMark_PassesAFailureOn()
  {
    var good = WriteFile("good.txt", "a\nb\n");
    var source = $$"""
      use std.io.files
      fn count(path: string): Result[int, files.FileError] {
        files.read_lines(path)? -> lines
        Ok(lines >> length)
      }
      [count("{{good}}"), count("{{InFolder("missing.txt")}}")] >> print
      """;

    Assert.Equal($"[Ok(2), Err(NotFound(path: \"{InFolder("missing.txt")}\"))]\n", Run(source));
  }

  // Lines as a lazy sequence, read a block (about 64 KB) at a time: the
  // same lines as read_lines gives, whatever the line endings and wherever
  // the blocks are cut.
  [Theory]
  [InlineData("")]
  [InlineData("one")]
  [InlineData("one\ntwo\n")]
  [InlineData("one\r\ntwo\r\n\r\nthree")]
  [InlineData("a\rb\rc")]
  [InlineData("\n\n\n")]
  public void Lines_AreTheSameAsReadLines(string text)
  {
    var path = WriteFile("input.txt", text);

    Assert.Equal("true\n", SameAsReadLines(path));
  }

  [Fact]
  public void Lines_AcrossManyBlocks_AreTheSameAsReadLines()
  {
    var text = new StringBuilder();
    for (var i = 0; i < 60000; i++)
    {
      text.Append($"line {i} ").Append('é', i % 23).Append(i % 3 == 0 ? "\r\n" : i % 7 == 0 ? "\r" : "\n");
    }

    Assert.Equal("true\n", SameAsReadLines(WriteFile("big.txt", text.ToString())));
  }

  // A line longer than a block, and a byte order mark, which is skipped.
  [Fact]
  public void Lines_TakeALongLine_AndSkipAByteOrderMark()
  {
    var path = WriteFile("long.txt", new string('x', 200000) + "\nend",
      new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

    Assert.Equal("[200000, 3]\n", Show($"\"{path}\" >> files.lines ?? std.seqs.empty() >> std.seqs.map(fn(l) {{ l >> length }}) >> std.seqs.to_list"));
  }

  [Fact]
  public void Lines_StopsReadingWhenAskedToStop()
  {
    var path = WriteFile("input.txt", "a\nb\nfind me\nc\n");
    var source = $"\"{path}\" >> files.lines ?? std.seqs.empty() >> std.seqs.find(fn(l) {{ l >> std.strings.starts_with(\"find\") }})";

    Assert.Equal("find me\n", Show(source));
  }

  [Fact]
  public void Lines_OfAMissingFile_IsTheError_AndOfAFolder_IsADirectory()
  {
    var missing = InFolder("missing.txt");
    var folder = _folder.Replace('\\', '/');

    Assert.Equal($"Err(NotFound(path: \"{missing}\"))\n", Show($"\"{missing}\" >> files.lines"));
    Assert.Equal($"Err(IsADirectory(path: \"{folder}\"))\n", Show($"\"{folder}\" >> files.lines"));
  }

  [Fact]
  public void Lines_GoIntoAFor()
  {
    var path = WriteFile("input.txt", "3\n4\n5\n");
    var source = $"\"{path}\" >> files.lines ?? std.seqs.empty() >> for line {{ line >> int }}";

    Assert.Equal("[3, 4, 5]\n", Show(source));
  }

  private static string SameAsReadLines(string path) =>
    Show($"((\"{path}\" >> files.lines ?>> std.seqs.to_list) == (\"{path}\" >> files.read_lines))");

  // Writing

  [Fact]
  public void Write_ReplacesTheFile_AndAppend_AddsToIt()
  {
    var path = InFolder("out.txt");
    var source = $"""
      use std.io.files
      "first\n" >> files.write("{path}") >> print
      "second\n" >> files.write("{path}") >> print
      "third\n" >> files.append("{path}") >> print
      """;

    Assert.Equal("Ok(none)\nOk(none)\nOk(none)\n", Run(source));
    Assert.Equal("second\nthird\n", File.ReadAllText(path));
  }

  [Fact]
  public void Write_PutsNoByteOrderMark_AndWritesUtf8()
  {
    var path = InFolder("out.txt");
    Run($"use std.io.files\n\"räksmörgås 👋\" >> files.write(\"{path}\") -> _");

    Assert.Equal(Encoding.UTF8.GetBytes("räksmörgås 👋"), File.ReadAllBytes(path));
  }

  [Fact]
  public void Append_MakesAFileThatIsntThere()
  {
    var path = InFolder("log.txt");
    Run($"use std.io.files\n\"one\" >> files.append(\"{path}\") -> _");

    Assert.Equal("one", File.ReadAllText(path));
  }

  [Fact]
  public void Write_IntoAMissingFolder_IsNotFound_AndIntoAFolder_IsADirectory()
  {
    var inMissing = InFolder("no-folder/out.txt");
    var folder = _folder.Replace('\\', '/');

    Assert.Equal($"Err(NotFound(path: \"{inMissing}\"))\n", Show($"\"x\" >> files.write(\"{inMissing}\")"));
    Assert.Equal($"Err(IsADirectory(path: \"{folder}\"))\n", Show($"\"x\" >> files.write(\"{folder}\")"));
  }

  // Folders

  [Fact]
  public void List_GivesTheNamesInTextOrder()
  {
    WriteFile("b.txt", "");
    WriteFile("a.txt", "");
    // a capital letter comes before the small ones (names that differ only
    // in case would be one file on Windows and macOS)
    WriteFile("C.txt", "");
    Directory.CreateDirectory(InFolder("sub"));

    Assert.Equal("Ok([\"C.txt\", \"a.txt\", \"b.txt\", \"sub\"])\n", Show($"\"{_folder.Replace('\\', '/')}\" >> files.list"));
  }

  [Fact]
  public void List_OfAFile_IsNotADirectory_AndOfNothing_IsNotFound()
  {
    var file = WriteFile("a.txt", "");
    var missing = InFolder("missing");

    Assert.Equal($"Err(NotADirectory(path: \"{file}\"))\n", Show($"\"{file}\" >> files.list"));
    Assert.Equal($"Err(NotFound(path: \"{missing}\"))\n", Show($"\"{missing}\" >> files.list"));
  }

  [Fact]
  public void CreateDirectory_MakesTheFoldersAbove_AndOneThereAlreadyIsFine()
  {
    var path = InFolder("a/b/c");

    Assert.Equal("Ok(none)\nOk(none)\n", Run($"use std.io.files\nfiles.create_directory(\"{path}\") >> print\n"
                                            + $"files.create_directory(\"{path}\") >> print"));
    Assert.True(Directory.Exists(path));
  }

  [Fact]
  public void CreateDirectory_WhereAFileIs_AlreadyExists()
  {
    var file = WriteFile("a.txt", "");

    Assert.Equal($"Err(AlreadyExists(path: \"{file}\"))\n", Show($"files.create_directory(\"{file}\")"));
  }

  [Fact]
  public void Exists_IsFile_AndIsDirectory_SayWhatIsThere()
  {
    var file = WriteFile("a.txt", "");
    var folder = _folder.Replace('\\', '/');
    var missing = InFolder("missing");

    Assert.Equal("[true, true, false]\n[true, false, false]\n[false, true, false]\n", Run($$"""
      use std.io.files
      ["{{file}}", "{{folder}}", "{{missing}}"] >> for p { p >> files.exists } >> print
      ["{{file}}", "{{folder}}", "{{missing}}"] >> for p { p >> files.is_file } >> print
      ["{{file}}", "{{folder}}", "{{missing}}"] >> for p { p >> files.is_directory } >> print
      """));
  }

  [Fact]
  public void Remove_TakesAFile_OrAnEmptyFolder_ButNotAFullOne()
  {
    var file = WriteFile("a.txt", "");
    Directory.CreateDirectory(InFolder("empty"));
    Directory.CreateDirectory(InFolder("full"));
    WriteFile("full/x.txt", "");
    var full = InFolder("full");

    Assert.Equal($"Ok(none)\nOk(none)\nErr(Other(path: \"{full}\", message: \"the folder isn't empty\"))\n"
                 + $"Err(NotFound(path: \"{file}\"))\n", Run($"""
      use std.io.files
      files.remove("{file}") >> print
      files.remove("{InFolder("empty")}") >> print
      files.remove("{full}") >> print
      files.remove("{file}") >> print
      """));
    Assert.False(File.Exists(file));
    Assert.True(Directory.Exists(full));
  }

  [Fact]
  public void Rename_MovesAFileOrAFolder_ButReplacesNothing()
  {
    var from = WriteFile("a.txt", "a");
    var taken = WriteFile("taken.txt", "keep");
    var to = InFolder("b.txt");
    Directory.CreateDirectory(InFolder("dir"));

    Assert.Equal($"Ok(none)\nErr(AlreadyExists(path: \"{taken}\"))\nOk(none)\n", Run($"""
      use std.io.files
      files.rename("{from}", "{to}") >> print
      files.rename("{to}", "{taken}") >> print
      files.rename("{InFolder("dir")}", "{InFolder("moved")}") >> print
      """));
    Assert.Equal("a", File.ReadAllText(to));
    Assert.Equal("keep", File.ReadAllText(taken));
    Assert.True(Directory.Exists(InFolder("moved")));
  }

  [Fact]
  public void Copy_CopiesAFile_ButReplacesNothing()
  {
    var from = WriteFile("a.txt", "a");
    var taken = WriteFile("taken.txt", "keep");
    var folder = _folder.Replace('\\', '/');

    Assert.Equal($"Ok(none)\nErr(AlreadyExists(path: \"{taken}\"))\nErr(IsADirectory(path: \"{folder}\"))\n"
                 + $"Err(NotFound(path: \"{InFolder("missing")}\"))\n", Run($"""
      use std.io.files
      files.copy("{from}", "{InFolder("b.txt")}") >> print
      files.copy("{from}", "{taken}") >> print
      files.copy("{folder}", "{InFolder("c.txt")}") >> print
      files.copy("{InFolder("missing")}", "{InFolder("d.txt")}") >> print
      """));
    Assert.Equal("a", File.ReadAllText(InFolder("b.txt")));
    Assert.Equal("keep", File.ReadAllText(taken));
  }

  // The old names are gone: std.io is a namespace now.
  [Theory]
  [InlineData("\"a\" >> std.io.read_file", "'std.io' has no module 'read_file'")]
  [InlineData("use std.io\n1 >> print", "'std.io' is a namespace, not a module")]
  public void TheOldReadFile_IsGone(string source, string message)
  {
    Assert.Equal(message, RunWithDiagnostics(source).Diagnostics[0].Message);
  }

  // The console

  [Fact]
  public void ReadAll_GivesTheRestOfTheInput()
  {
    var (output, diagnostics) = RunWithDiagnostics(
      "use std.io.console\nconsole.read_line() >> print\nconsole.read_all() >> write", input: "one\ntwo\nthree\n");

    Assert.Empty(diagnostics);
    Assert.Equal("one\ntwo\nthree\n", output);
  }

  [Fact]
  public void Eprint_WritesToTheErrorOutput()
  {
    var debug = new StringWriter { NewLine = "\n" };
    var (output, diagnostics) = RunWithDiagnostics(
      "use std.io.console\n\"to the output\" >> print\n[1, 2] >> console.eprint\n\"oops\" >> console.eprint", debug);

    Assert.Empty(diagnostics);
    Assert.Equal("to the output\n", output);
    Assert.Equal("[1, 2]\noops\n", debug.ToString());
  }

  // Paths, as text

  [Theory]
  [InlineData("paths.join(\"data\", \"day1.txt\")", "data/day1.txt")]
  [InlineData("paths.join(\"data/\", \"day1.txt\")", "data/day1.txt")]
  [InlineData("paths.join(\"\", \"day1.txt\")", "day1.txt")]
  [InlineData("paths.join(\"data\", \"/etc/x\")", "/etc/x")]
  [InlineData("paths.parent(\"data/in/day1.txt\")", "data/in")]
  [InlineData("paths.parent(\"day1.txt\")", "")]
  [InlineData("paths.parent(\"/day1.txt\")", "/")]
  [InlineData("paths.parent(\"data\\\\day1.txt\")", "data")]
  [InlineData("paths.name(\"data/in/day1.txt\")", "day1.txt")]
  [InlineData("paths.name(\"day1.txt\")", "day1.txt")]
  [InlineData("paths.extension(\"data/day1.txt\") ?? \"-\"", "txt")]
  [InlineData("paths.extension(\"archive.tar.gz\") ?? \"-\"", "gz")]
  [InlineData("paths.extension(\"data/README\") ?? \"-\"", "-")]
  [InlineData("paths.extension(\".gitignore\") ?? \"-\"", "-")]
  [InlineData("paths.extension(\"v1.2/README\") ?? \"-\"", "-")]
  [InlineData("paths.without_extension(\"data/day1.txt\")", "data/day1")]
  [InlineData("paths.without_extension(\"data/README\")", "data/README")]
  public void Paths_AreTakenApartAsText(string expression, string expected)
  {
    Assert.Equal(expected + "\n", Show(expression));
  }

  // A folder walked with list and join: what a program does with them.
  [Fact]
  public void ListAndJoin_WalkAFolder()
  {
    WriteFile("a.txt", "1\n2\n");
    WriteFile("b.txt", "3\n");
    var folder = _folder.Replace('\\', '/');
    var source = $$"""
      use std.io.files
      use std.paths
      fn total(folder: string): Result[int, files.FileError] {
        0 -> mut sum
        files.list(folder)? >> for name {
          paths.join(folder, name) >> files.read_lines? >> for line { line >> int } -> numbers
          sum + (numbers >> std.lists.sum) => sum
        }
        Ok(sum)
      }
      "{{folder}}" >> total >> print
      """;

    Assert.Equal("Ok(6)\n", Run(source));
  }
}
