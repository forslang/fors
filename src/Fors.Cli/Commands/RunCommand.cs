using System.CommandLine;
using System.CommandLine.Parsing;
using System.Diagnostics;

namespace Fors.Cli.Commands;

public class RunCommand : Command
{
  private readonly Argument<string> _file = new("file")
  {
    Description = $"the {FileExtensions.Source} or {FileExtensions.Compiled} file to run "
                  + "(the project's main file if left out)",
    Arity = ArgumentArity.ZeroOrOne,
  };

  // `fors run day1.fors input.txt`, or `fors run -- input.txt` for the
  // project's main file: what the program gets from std.env.arguments. One
  // starting with `-` goes after `--`.
  private readonly Argument<string[]> _arguments = new("arguments")
  {
    Description = "arguments for the program, after its file, or after '--' (always when one starts with '-')",
    Arity = ArgumentArity.ZeroOrMore,
  };

  private readonly Option<bool> _tokens = new("--tokens")
  {
    Description = "print the tokens instead of running"
  };

  private readonly Option<bool> _ast = new("--ast")
  {
    Description = "print the ast instead of running"
  };

  private readonly Option<bool> _bytecode = new("--bytecode")
  {
    Description = "print the bytecode instead of running"
  };

  private readonly Option<bool> _trace = new("--trace")
  {
    Description = "print every pipe stage's value as it runs (to stderr)"
  };

  private readonly Option<string> _errorFormat = ErrorFormatOption.Create();

  private bool _tracing;

  private string[] _programArguments = [];

  private readonly (Option<bool> Option, DumpKind Kind)[] _dumps;

  private ErrorFormat _format;

  public RunCommand() : base("run", $"runs a {FileExtensions.Source} or {FileExtensions.Compiled} file")
  {
    Add(_file);
    Add(_arguments);
    Add(_tokens);
    Add(_ast);
    Add(_bytecode);
    Add(_trace);
    Add(_errorFormat);
    SetAction(Run);

    _dumps = [(_tokens, DumpKind.Tokens), (_ast, DumpKind.Ast), (_bytecode, DumpKind.Bytecode)];

    Validators.Add(FlagValidator);
  }

  private int Run(ParseResult result)
  {
    _format = ErrorFormatOption.Parse(result.GetValue(_errorFormat));
    _tracing = result.GetValue(_trace);
    var (file, programArguments) = FileAndArguments(result);
    _programArguments = programArguments;

    // Without a file, the project's main file.
    var path = file;
    if (path is null)
    {
      if (ProjectCheck.FindMain(_format) is not { } main)
      {
        return ExitCode.Failure;
      }

      path = main.Path;
    }

    var isCompiled = path.EndsWith(FileExtensions.Compiled, StringComparison.OrdinalIgnoreCase);
    var dumpKind = _dumps.SingleOrDefault(dump => result.GetValue(dump.Option)).Kind;

    if (isCompiled)
    {
      if (_tracing)
      {
        return ConsoleWriter.Fail($"--trace is not supported for {FileExtensions.Compiled} files: run the source");
      }

      return RunCompiled(path);
    }

    if (!Source.TryRead(path, out var source, out var error))
    {
      return ConsoleWriter.Fail(error);
    }

    if (!ProjectCheck.IsValid(path, _format))
    {
      return ExitCode.Failure;
    }

    return dumpKind switch
    {
      DumpKind.None => RunSource(source, path),
      DumpKind.Bytecode => DumpBytecode(source, path),
      DumpKind.Tokens => DumpTokens(Pipeline.Parse(source), path, source),
      DumpKind.Ast => DumpAst(Pipeline.Parse(source), path, source),
      _ => throw new UnreachableException($"unhandled dump kind: {dumpKind}")
    };
  }

  private int RunCompiled(string path)
  {
    if (!Source.TryReadBytes(path, out var bytes, out var error))
    {
      return ConsoleWriter.Fail(error);
    }

    var exitCode = ExitCode.Success;
    var result = Pipeline.RunBytecode(bytes, Console.Out, Console.Error, code => exitCode = code, Console.In,
      _programArguments);
    return result is { FileError: null, SourceName: { } sourceName }
      ? Exited(Finish(result.Diagnostics, sourceName, ReadSourceIfThere(sourceName)), exitCode)
      : ConsoleWriter.Fail($"{path}: {result.FileError}");
  }

  // Warnings are shown before the program runs, and with its errors when it
  // doesn't compile; they never make it fail.
  private int RunSource(string source, string path)
  {
    var exitCode = ExitCode.Success;
    var errors = Pipeline.Run(source, Console.Out, Console.Error, warnings =>
    {
      DiagnosticsReporter.Report(warnings, path, source, _format);
      if (_format == ErrorFormat.Frame)
      {
        Console.Error.Write('\n');
      }
    }, path, _tracing, code => exitCode = code, Console.In, _programArguments);
    return Exited(Finish(errors, path, source), exitCode);
  }

  // A program that ran without errors exits with the code it gave `exit`.
  private static int Exited(int finished, int exitCode) => finished == ExitCode.Success ? exitCode : finished;

  private int DumpBytecode(string source, string path)
  {
    var compiled = Pipeline.Compile(source, path: path, trace: _tracing);
    Dump.Bytecode(compiled.Disassembly);
    return Finish([.. compiled.Diagnostics, .. compiled.Warnings], path, source);
  }

  private int DumpTokens(Fors.Parsing.ParseResult parseResult, string path, string source)
  {
    Dump.Tokens(parseResult.Tokens);
    return Finish(parseResult.Diagnostics, path, source);
  }

  private int DumpAst(Fors.Parsing.ParseResult parseResult, string path, string source)
  {
    Dump.Ast(parseResult.Program);
    return Finish(parseResult.Diagnostics, path, source);
  }

  private int Finish(IReadOnlyList<Diagnostic> diagnostics, string path, string? source)
  {
    if (!diagnostics.Any())
    {
      return ExitCode.Success;
    }

    DiagnosticsReporter.Report([.. diagnostics.OrderBy(d => d.Span.Start.Index)], path, source, _format);
    return diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) ? ExitCode.Failure : ExitCode.Success;
  }

  // A built file only records its source's name; the frame shows the source
  // if it is still there (it may have changed since the build).
  private static string? ReadSourceIfThere(string path)
  {
    try
    {
      return File.Exists(path) ? File.ReadAllText(path) : null;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }

  // The file and the program's arguments. Everything after `--` is for the
  // program, as with `cargo run -- …`, so `fors run -- input.txt` runs the
  // project's main file; System.CommandLine would bind the first value after
  // `--` to the file, so the values after it are counted from the tokens
  // (none of them can be an option's value).
  public (string? File, string[] Arguments) FileAndArguments(ParseResult result)
  {
    var file = result.GetValue(_file);
    string[] bound = [.. file is null ? [] : new[] { file }, .. result.GetValue(_arguments) ?? []];
    var afterDoubleDash = result.Tokens
      .SkipWhile(t => t.Type != TokenType.DoubleDash)
      .Count(t => t.Type == TokenType.Argument);
    return afterDoubleDash >= bound.Length ? (null, bound) : (bound[0], bound[1..]);
  }

  private void FlagValidator(CommandResult result)
  {
    if (_dumps.Count(dump => result.GetValue(dump.Option)) > 1)
    {
      result.AddError("use only one of --tokens, --ast and --bytecode");
      return;
    }

    if (result.GetValue(_trace) && (result.GetValue(_tokens) || result.GetValue(_ast)))
    {
      result.AddError("--trace can't be used with --tokens or --ast");
      return;
    }

    var path = result.GetValue(_file);
    if (path is null)
    {
      return;
    }

    var isCompiled = path.EndsWith(FileExtensions.Compiled, StringComparison.OrdinalIgnoreCase);
    var dump = _dumps.SingleOrDefault(dump => result.GetValue(dump.Option));
    if (dump.Kind != DumpKind.None && isCompiled)
    {
      result.AddError($"{dump.Option.Name} is not supported for {FileExtensions.Compiled} files");
      return;
    }

    if (result.GetValue(_trace) && isCompiled)
    {
      result.AddError($"--trace is not supported for {FileExtensions.Compiled} files");
    }
  }
}
