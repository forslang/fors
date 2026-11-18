using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace Fors.Cli;

// `fors test`: a file's tests built into one native
// executable (inside a project in its configuration's build folder as
// <name>.tests, build/debug by default, else in
// the cache folder `run` uses), run once per test with the test's number,
// so a failing test can't stop the others, as the VM gives each test a VM
// of its own. The runtime writes what happened to a report file (see the
// runtime's test module), read back into the same results the VM gives.
public static class NativeTests
{
  // The file's tests' results, or null when the executable couldn't be
  // linked (the reason printed) or the file can't be built natively here
  // (the reason in fallback, printed by the caller, which runs the tests on
  // the VM instead).
  public static TestRunResult? Run(string source, string path, Func<string, bool> only, ErrorFormat format,
    out string? fallback, NativeConfiguration configuration = NativeConfiguration.Debug)
  {
    fallback = NativeBuild.Unavailable();
    if (fallback is not null)
    {
      return null;
    }

    var emitted = Pipeline.EmitLlvm(source, path, tests: true);
    if (emitted.Refused)
    {
      fallback = NativeBuild.Refusal(path, emitted.Diagnostics[0]);
      return null;
    }

    if (emitted.Diagnostics.Count > 0)
    {
      return new TestRunResult(emitted.Diagnostics, emitted.Warnings, []);
    }

    if (!ProjectCheck.TryRead(path, format, out var project))
    {
      return null;
    }

    var output = project is { } found
      ? Commands.BuildCommand.OutputFor(path, found, "", out _, configuration) + ".tests"
      : Path.Combine(NativeBuild.CacheFolder(path, configuration), Path.GetFileNameWithoutExtension(path) + ".tests");
    if (NativeBuild.TryLinkProgram(emitted.Text, output, createFolder: true, configuration) is not { } executable)
    {
      return null;
    }

    var tests = Pipeline.Parse(source).Program.Tests;
    var results = new List<TestResult>();
    for (var i = 0; i < tests.Count; i++)
    {
      if (only(tests[i].Name))
      {
        results.Add(RunOne(executable, i, tests[i].Name, tests[i].NameSpan, source, path));
      }
    }

    return new TestRunResult([], emitted.Warnings, results);
  }

  private static TestResult RunOne(string executable, int index, string name, Span span, string source, string path)
  {
    var report = Path.Combine(Path.GetTempPath(), $"fors-test-{Guid.NewGuid():N}");
    var start = new ProcessStartInfo(Path.GetFullPath(executable))
    {
      RedirectStandardInput = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      Environment = { ["FORS_TEST_REPORT"] = report },
    };
    start.ArgumentList.Add(index.ToString(CultureInfo.InvariantCulture));
    try
    {
      using var process = Process.Start(start)!;
      process.StandardInput.Close();
      var errors = process.StandardError.ReadToEndAsync();
      var output = process.StandardOutput.ReadToEnd();
      process.WaitForExit();
      output += errors.Result;
      var fields = ReadReport(report);
      return fields switch
      {
        ["passed"] => new TestResult(name, span, null, null, null, output),
        ["failed", var line, var column, { } message, var expected, var actual, var file, var endLine,
          var endColumn] =>
          new TestResult(name, span, new Diagnostic(message, At(source, path, line, column, file, endLine, endColumn)),
            expected, actual, output),
        ["exit", var code] => new TestResult(name, span, new Diagnostic($"the test called exit({code})", span), null,
          null, output),
        _ => new TestResult(name, span,
          new Diagnostic($"the test stopped without finishing (exit code {process.ExitCode})", span), null, null,
          output),
      };
    }
    catch (Win32Exception ex)
    {
      return new TestResult(name, span, new Diagnostic($"can't run the tests' executable: {ex.Message}", span), null,
        null, "");
    }
    finally
    {
      File.Delete(report);
    }
  }

  // The report's fields: the first line, then each field as its length in
  // bytes on a line and its bytes (null for a length of -1).
  internal static List<string?> ReadReport(string report)
  {
    if (!File.Exists(report))
    {
      return [];
    }

    var bytes = File.ReadAllBytes(report);
    var fields = new List<string?>();
    var at = Array.IndexOf(bytes, (byte)'\n');
    if (at < 0)
    {
      return [];
    }

    fields.Add(System.Text.Encoding.UTF8.GetString(bytes, 0, at));
    at++;
    while (at < bytes.Length)
    {
      var end = Array.IndexOf(bytes, (byte)'\n', at);
      if (end < 0 || !int.TryParse(bytes.AsSpan(at, end - at), CultureInfo.InvariantCulture, out var length))
      {
        return [];
      }

      at = end + 1;
      if (length < 0)
      {
        fields.Add(null);
        continue;
      }

      if (at + length > bytes.Length)
      {
        return [];
      }

      fields.Add(System.Text.Encoding.UTF8.GetString(bytes, at, length));
      at += length + 1;
    }

    return fields;
  }

  // The place a failure names: in the program's file, or in a module's when
  // the report names one (its source read to find the place's indices, as
  // the frame shows it), from where it starts to where it ends.
  internal static Span At(string source, string path, string? line, string? column, string? file = null,
    string? endLine = null, string? endColumn = null)
  {
    if (file is not null)
    {
      try
      {
        source = File.ReadAllText(file);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
      {
        source = "";
      }
    }

    var start = PositionAt(source, file, line, column);
    var end = endLine is null || endColumn is null ? start : PositionAt(source, file, endLine, endColumn);
    return new Span(start, end.Index < start.Index ? start : end);
  }

  private static Position PositionAt(string source, string? file, string? line, string? column)
  {
    var lineNumber = int.TryParse(line, CultureInfo.InvariantCulture, out var l) ? l : 1;
    var columnNumber = int.TryParse(column, CultureInfo.InvariantCulture, out var c) ? c : 1;
    var index = 0;
    for (var current = 1; current < lineNumber && index < source.Length; current++)
    {
      var next = source.IndexOf('\n', index);
      index = next < 0 ? source.Length : next + 1;
    }

    return new Position(Math.Min(index + columnNumber - 1, source.Length), lineNumber, columnNumber)
    {
      File = file,
    };
  }
}
