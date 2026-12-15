using System.CommandLine;
using System.Text;

namespace Fors.Cli.Commands;

// `fors test`: runs the `test "…" { … }` blocks of the .fors files given,
// or of every .fors file in the folders given (the current folder if left
// out), skipping the folders fmt skips; with --filter, only the tests whose
// names hold the text (or, with --exact, are it). Files without tests to
// run aren't compiled.
// Each test runs on its own, without its file's top-level code; a failed
// assert stops only its own test. Fails if any test fails or any file with
// tests has errors.
public class TestCommand : Command
{
  private const string Green = "\e[32m";
  private const string Red = "\e[31m";
  private const string Bold = "\e[1m";
  private const string Reset = "\e[0m";

  // A value longer than this is shown around its first difference.
  private const int ShownWidth = 100;

  private readonly Argument<string[]> _paths = new("paths")
  {
    Description = "the files and folders whose tests to run (the current folder if left out)",
    Arity = ArgumentArity.ZeroOrMore,
  };

  private readonly Option<string> _filter = new("--filter", "-f")
  {
    Description = "run only the tests whose names hold this text (ignoring case)",
  };

  private readonly Option<bool> _exact = new("--exact")
  {
    Description = "with --filter, run only the tests named exactly that",
  };

  private readonly Option<string> _errorFormat = ErrorFormatOption.Create();

  // The tests are built into a native executable, then run (see
  // NativeTests); with --vm, or when a file can't be built natively here,
  // they run on the VM.
  private readonly Option<bool> _vm = ConfigurationOption.CreateVm("run the tests on the VM");

  private readonly Option<string> _configuration = ConfigurationOption.Create(NativeConfiguration.Debug);

  private readonly Option<bool> _rebuild = RebuildOption.Create();

  public TestCommand() : base("test", "runs the tests in Fors files")
  {
    Add(_paths);
    Add(_filter);
    Add(_exact);
    Add(_errorFormat);
    Add(_vm);
    Add(_configuration);
    Add(_rebuild);
    SetAction(Run);
    Validators.Add(result =>
    {
      if (ConfigurationOption.Misplaced(result, _configuration, _vm) is { } misplaced)
      {
        result.AddError(misplaced);
      }
    });
  }

  private int Run(ParseResult result)
  {
    var paths = result.GetValue(_paths) is { Length: > 0 } given ? given : ["."];
    var format = ErrorFormatOption.Parse(result.GetValue(_errorFormat));
    var filter = result.GetValue(_filter);
    var exact = result.GetValue(_exact);
    var vm = result.GetValue(_vm);
    var configuration = ConfigurationOption.Parse(result.GetValue(_configuration));
    RebuildOption.Apply(result.GetValue(_rebuild));
    Pipeline.BuildConfiguration = ConfigurationOption.Name(configuration);
    Func<string, bool> only = filter is null ? _ => true
      : exact ? name => name == filter
      : name => name.Contains(filter, StringComparison.OrdinalIgnoreCase);
    var color = !Console.IsOutputRedirected;
    var failed = false;
    var (passed, failures, files, broken) = (0, 0, 0, 0);
    // a failure's frame ends with a blank line; the summary wants one too
    var endsBlank = false;

    foreach (var path in paths)
    {
      if (!File.Exists(path) && !Directory.Exists(path))
      {
        ConsoleWriter.Fail($"'{path}' not found");
        failed = true;
        continue;
      }

      if (File.Exists(path) && !path.EndsWith(FileExtensions.Source, StringComparison.OrdinalIgnoreCase))
      {
        ConsoleWriter.Fail($"'{path}' is not a .fors file");
        failed = true;
        continue;
      }

      var unreadable = new List<string>();
      var found = File.Exists(path)
        ? [path]
        : FmtCommand.FilesIn(path, unreadable)
          .Where(f => f.EndsWith(FileExtensions.Source, StringComparison.OrdinalIgnoreCase));
      foreach (var file in found)
      {
        // the project's file checked and its packages fetched, as run does
        if (!ProjectCheck.TryRead(file, format, out _))
        {
          failed = true;
          continue;
        }

        if (!Source.TryRead(file, out var source, out var error))
        {
          ConsoleWriter.Fail(error);
          failed = true;
          continue;
        }

        if (!Pipeline.TestNames(source).Any(only))
        {
          continue;
        }

        files++;
        endsBlank = false;
        var shown = ConsoleWriter.FormatPath(file);
        Console.Out.WriteLine(Paint(shown, Bold, color));
        string? fallback = null;
        var tested = vm
          ? Pipeline.Test(source, file, only)
          : NativeTests.Run(source, file, only, format, out fallback, configuration);
        if (fallback is not null)
        {
          Console.Out.Flush();
          NativeBuild.Unbuildable("can't build its tests natively", fallback);
          broken++;
          failed = true;
          continue;
        }
        if (tested is null)
        {
          broken++;
          failed = true;
          continue;
        }

        if (tested.Diagnostics.Count > 0)
        {
          Console.Out.WriteLine($"  {Paint("✗", Red, color)} the file has errors, so no test ran");
          Console.Out.Flush();
          DiagnosticsReporter.Report(tested.Diagnostics, shown, source, format);
          broken++;
          failed = true;
          continue;
        }

        foreach (var test in tested.Tests)
        {
          if (test.Passed)
          {
            passed++;
            endsBlank = false;
            Console.Out.WriteLine($"  {Paint("✓", Green, color)} {test.Name}");
            continue;
          }

          failures++;
          Console.Out.WriteLine($"  {Paint("✗", Red, color)} {test.Name}");
          Console.Out.Write(Failure(test, shown, source, format, color));
          Console.Out.WriteLine();
          endsBlank = true;
        }
      }

      foreach (var message in unreadable)
      {
        ConsoleWriter.Fail(message);
        failed = true;
      }
    }

    var total = passed + failures;
    if (total == 0 && !failed)
    {
      Console.Out.WriteLine(filter is null ? "no tests found" : $"no test's name matches '{filter}'");
      return ExitCode.Success;
    }

    var summary = $"{total} {(total == 1 ? "test" : "tests")} in {files} {(files == 1 ? "file" : "files")}: "
                  + $"{passed} passed, {failures} failed"
                  + (broken > 0 ? $", {broken} {(broken == 1 ? "file" : "files")} with errors" : "");
    if (!endsBlank)
    {
      Console.Out.WriteLine();
    }

    Console.Out.WriteLine(Paint(summary, failures > 0 || broken > 0 ? Red + Bold : Green + Bold, color));
    return failed || failures > 0 ? ExitCode.Failure : ExitCode.Success;
  }

  // Why a test failed: the error in its frame (or one line, with --error-
  // format short), then the two values of a failed assert_eq with a mark
  // under their first difference, then what the test printed. An error in
  // a module the test reached is shown in that module's file.
  public static string Failure(TestResult test, string path, string source, ErrorFormat format, bool color)
  {
    var text = new StringBuilder();
    var failure = test.Failure!;
    var files = DiagnosticsReporter.Files(path, source);
    var (shown, shownSource) = files(failure.File);
    if (test is { Expected: { } expected, Actual: { } actual })
    {
      failure = failure with { Notes = null };
      text.Append(format == ErrorFormat.Short
        ? DiagnosticRenderer.RenderShort(failure, shown)
        : DiagnosticRenderer.Render(failure, shown, shownSource, color, files));
      text.Append(Difference(expected, actual, color));
    }
    else
    {
      text.Append(format == ErrorFormat.Short
        ? DiagnosticRenderer.RenderShort(failure, shown)
        : DiagnosticRenderer.Render(failure, shown, shownSource, color, files));
    }

    if (test.Output != "")
    {
      text.Append("  output:\n");
      foreach (var line in test.Output.TrimEnd('\n').Split('\n'))
      {
        text.Append("    ").Append(line).Append('\n');
      }
    }

    return text.ToString();
  }

  //   expected: [1, 2, 3, 4]
  //   actual:   [1, 2, 9, 4]
  //                    ^
  // Values longer than ShownWidth are cut around the difference, both at
  // the same place, so the mark lines up.
  public static string Difference(string expected, string actual, bool color)
  {
    var expectedRunes = expected.EnumerateRunes().ToArray();
    var actualRunes = actual.EnumerateRunes().ToArray();
    var same = 0;
    while (same < expectedRunes.Length && same < actualRunes.Length && expectedRunes[same] == actualRunes[same])
    {
      same++;
    }

    var start = Math.Max(0, same - ShownWidth / 2);
    var expectedShown = Window(expectedRunes, start);
    var actualShown = Window(actualRunes, start);
    var before = (start > 0 ? "…" : "") + string.Concat(actualRunes[start..same].Select(r => r.ToString()));

    const string expectedLabel = "  expected: ";
    const string actualLabel = "  actual:   ";
    return $"{expectedLabel}{Paint(expectedShown, Green, color)}\n"
           + $"{actualLabel}{Paint(actualShown, Red, color)}\n"
           + $"{new string(' ', actualLabel.Length + DiagnosticRenderer.Width(before))}{Paint("^", Red, color)}\n";
  }

  private static string Window(Rune[] runes, int start)
  {
    var end = Math.Min(runes.Length, start + ShownWidth);
    return (start > 0 ? "…" : "") + string.Concat(runes[start..end].Select(r => r.ToString()))
                                  + (end < runes.Length ? "…" : "");
  }

  private static string Paint(string text, string style, bool color) => color ? $"{style}{text}{Reset}" : text;
}
