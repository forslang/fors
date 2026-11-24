using Fors.Cli.Commands;

namespace Fors.Tests;

// The command line as System.CommandLine parses it: which command was
// chosen, what it was given, and which usage errors the validators add.
// Nothing is run here; CommandRunTests runs the commands.
public class CommandTests
{
  private static System.CommandLine.ParseResult Parse(params string[] args) => new ForsCommand().Parse(args);

  private static System.CommandLine.ParseResult Valid(params string[] args)
  {
    var result = Parse(args);
    Assert.Empty(ForsCommand.UsageErrors(result));
    return result;
  }

  private static string[] Errors(params string[] args)
  {
    var errors = ForsCommand.UsageErrors(Parse(args));
    Assert.NotEmpty(errors);
    return [.. errors];
  }

  [Theory]
  [InlineData("a.fors")]
  [InlineData("notes.txt")]
  [InlineData("examples/fizz buzz.fors")]
  public void Run_TakesAFileAsGiven(string file)
  {
    var result = Valid("run", file);

    Assert.Equal("run", result.CommandResult.Command.Name);
    Assert.Equal(file, result.GetValue<string>("file"));
  }

  [Theory]
  [InlineData("--tokens")]
  [InlineData("--ast")]
  [InlineData("--bytecode")]
  public void Run_TakesADumpFlagBeforeOrAfterTheFile(string flag)
  {
    Assert.True(Valid("run", "a.fors", flag).GetValue<bool>(flag));
    Assert.True(Valid("run", flag, "a.fors").GetValue<bool>(flag));
  }

  [Fact]
  public void Run_WithoutADumpFlag_SetsNone()
  {
    var result = Valid("run", "a.fors");

    Assert.False(result.GetValue<bool>("--tokens"));
    Assert.False(result.GetValue<bool>("--ast"));
    Assert.False(result.GetValue<bool>("--bytecode"));
  }

  [Theory]
  [InlineData("--tokens", "--ast")]
  [InlineData("--ast", "--bytecode")]
  [InlineData("--tokens", "--bytecode")]
  public void Run_WithTwoDumpFlags_IsAnError(string first, string second)
  {
    Assert.Equal(["use only one of --tokens, --ast and --bytecode"], Errors("run", "a.fors", first, second));
  }

  [Fact]
  public void Run_WithAllThreeDumpFlags_GivesOneError()
  {
    Assert.Single(Errors("run", "a.fors", "--tokens", "--ast", "--bytecode"));
  }

  [Theory]
  [InlineData("run", "a.fors", "--trace")]
  [InlineData("run", "a.fors", "--trace", "--bytecode")]
  [InlineData("run", "--trace")]
  public void Run_WithTrace_IsFine(params string[] args)
  {
    Assert.True(Valid(args).GetValue<bool>("--trace"));
  }

  [Theory]
  [InlineData("--tokens")]
  [InlineData("--ast")]
  public void Run_TraceWithATokenOrAstDump_IsAnError(string flag)
  {
    Assert.Equal(["--trace can't be used with --tokens or --ast"], Errors("run", "a.fors", "--trace", flag));
  }

  [Theory]
  [InlineData("--trace")]
  [InlineData("--tokens")]
  [InlineData("--bytecode")]
  public void Run_WatchWithADumpOrTrace_IsAnError(string flag)
  {
    Assert.Equal(["--watch runs the program; it can't be used with --trace, --tokens, --ast or --bytecode"],
      Errors("run", "a.fors", "--watch", flag));
  }

  [Fact]
  public void Run_HotWithADumpOrAConfiguration_IsAnError()
  {
    Assert.Equal(["--hot runs the program; it can't be used with --trace, --tokens, --ast or --bytecode"],
      Errors("run", "a.fors", "--hot", "--ast"));
    Assert.Equal(["--configuration is for native builds, not with --hot"],
      Errors("run", "a.fors", "--hot", "-c", "release"));
  }

  [Fact]
  public void Build_HasNoTrace()
  {
    Assert.NotEmpty(Errors("build", "a.fors", "--trace"));
  }

  [Theory]
  [InlineData("demo")]
  [InlineData("my_app")]
  [InlineData("calc-2")]
  [InlineData("A")]
  public void New_TakesAPlainName(string name)
  {
    Assert.Equal(name, Valid("new", name).GetValue<string>("name"));
  }

  [Fact]
  public void New_TakesAFolder()
  {
    Assert.Equal("tools/calc", Valid("new", "calc", "-o", "tools/calc").GetValue<string>("--output"));
  }

  [Theory]
  [InlineData("my app")]
  [InlineData("2fast")]
  [InlineData("_hidden")]
  [InlineData("a.b")]
  public void New_RefusesANameThatIsntAPlainWord(string name)
  {
    Assert.Equal(
      [$"'{name}' can't be a project's name: use letters, digits, '_' and '-', starting with a letter"],
      Errors("new", name));
  }

  // `.` is tried by hand: the tests' own folder, net10.0, isn't a valid name.
  [Theory]
  [InlineData("tools/calc")]
  [InlineData("../calc")]
  public void New_TakesAFolderInsteadOfAName(string folder)
  {
    Assert.Equal(folder, Valid("new", folder).GetValue<string>("name"));
  }

  [Fact]
  public void New_RefusesAFolderWhoseNameIsntAPlainWord()
  {
    Assert.Equal(
      ["the folder's name 'my app' can't be a project's name: use letters, digits, '_' and '-', starting with a "
       + "letter, or name it with 'fors new <name> -o tools/my app'"],
      Errors("new", "tools/my app"));
  }

  [Fact]
  public void New_RefusesAFolderAndOutputTogether()
  {
    Assert.Equal(["'tools/calc' is a folder: with -o, give the project's name (fors new <name> -o tools/calc)"],
      Errors("new", "tools/calc", "-o", "x"));
  }

  [Fact]
  public void New_NeedsAName()
  {
    Assert.NotEmpty(Errors("new"));
  }

  // Any file that isn't compiled is read as source, so a dump of it is fine.
  [Fact]
  public void Run_ADumpOfAnyOtherFile_IsFine()
  {
    Valid("run", "notes.txt", "--ast");
  }

  // Without a file, run starts from the project's main file.
  [Theory]
  [InlineData("run")]
  [InlineData("run", "--tokens")]
  [InlineData("build")]
  [InlineData("build", "-o", "out/prog")]
  public void WithoutAFile_TheProjectsMainFileIsUsed(params string[] args)
  {
    Valid(args);
  }

  [Fact]
  public void Run_WithTwoDumpFlagsAndNoFile_IsAnError()
  {
    Assert.NotEmpty(Errors("run", "--ast", "--bytecode"));
  }

  // What follows the file is for the program; one starting with '-' only
  // after '--', so a mistyped option is still an error.
  [Fact]
  public void Run_TakesArgumentsForTheProgram_AfterTheFile()
  {
    Assert.Equal(["input.txt", "2", "--verbose"],
      Valid("run", "a.fors", "input.txt", "2", "--", "--verbose").GetValue<string[]>("arguments")!);
  }

  // Everything after `--` is for the program, so without a file before it
  // the project's main file runs with them.
  [Theory]
  [InlineData(new[] { "run" }, null, new string[0])]
  [InlineData(new[] { "run", "--", "input.txt", "2" }, null, new[] { "input.txt", "2" })]
  [InlineData(new[] { "run", "--", "--verbose" }, null, new[] { "--verbose" })]
  [InlineData(new[] { "run", "--trace", "--error-format", "short", "--", "x" }, null, new[] { "x" })]
  [InlineData(new[] { "run", "a.fors", "input.txt" }, "a.fors", new[] { "input.txt" })]
  [InlineData(new[] { "run", "a.fors", "x", "--", "y" }, "a.fors", new[] { "x", "y" })]
  [InlineData(new[] { "run", "a.fors", "--", "--v" }, "a.fors", new[] { "--v" })]
  public void Run_TellsTheFileFromTheProgramsArguments(string[] args, string? file, string[] arguments)
  {
    var result = Valid(args);

    var split = ((RunCommand)result.CommandResult.Command).FileAndArguments(result);

    Assert.Equal(file, split.File);
    Assert.Equal(arguments, split.Arguments);
  }

  [Fact]
  public void Run_WithAnArgumentStartingWithADash_BeforeDoubleDash_IsAnError()
  {
    Assert.Equal(
      ["Unrecognized command or argument '--verbose' (an argument for the program that starts with '-' goes after '--')"],
      Errors("run", "a.fors", "x", "--verbose"));
  }

  [Theory]
  [InlineData("--ats")]
  [InlineData("--AST")]
  [InlineData("-o")]
  public void Run_WithAnUnknownOption_IsAnError(string option)
  {
    Assert.NotEmpty(Errors("run", "a.fors", option));
  }

  [Theory]
  [InlineData("a.fors")]
  [InlineData("A.FORS")]
  [InlineData("examples/fizz buzz.fors")]
  public void Build_TakesASourceFileAsGiven(string file)
  {
    var result = Valid("build", file);

    Assert.Equal("build", result.CommandResult.Command.Name);
    Assert.Equal(file, result.GetValue<string>("file"));
    Assert.Null(result.GetValue<string>("--out"));
  }

  [Theory]
  [InlineData("--out")]
  [InlineData("-o")]
  public void Build_TakesAnOutputPath(string option)
  {
    Assert.Equal("out/prog", Valid("build", "a.fors", option, "out/prog").GetValue<string>("--out"));
  }

  [Theory]
  [InlineData("a.istapp")]
  [InlineData("notes.txt")]
  [InlineData("fors")]
  public void Build_OfAFileThatIsNotSource_IsAnError(string file)
  {
    Assert.Equal([$"'{file}' is not a .fors file"], Errors("build", file));
  }

  [Fact]
  public void Build_WithoutAnOutputPathAfterTheOption_IsAnError()
  {
    Assert.NotEmpty(Errors("build", "a.fors", "-o"));
  }

  [Theory]
  [InlineData("--tokens")]
  [InlineData("--ast")]
  [InlineData("--bytecode")]
  public void Build_HasNoDumpFlags(string flag)
  {
    Assert.NotEmpty(Errors("build", "a.fors", flag));
  }

  [Fact]
  public void NoCommand_IsAnError()
  {
    Assert.NotEmpty(Errors());
  }

  // The file used to be given straight to the root command; now it always
  // goes after run or build.
  [Fact]
  public void AFileWithoutACommand_IsAnError()
  {
    Assert.NotEmpty(Errors("a.fors"));
  }

  [Fact]
  public void AnUnknownCommand_IsAnError()
  {
    Assert.NotEmpty(Errors("compile", "a.fors"));
  }

  [Theory]
  [InlineData("--help")]
  [InlineData("run", "--help")]
  [InlineData("build", "--help")]
  public void Help_IsNotAnError(params string[] args)
  {
    Valid(args);
  }
}
