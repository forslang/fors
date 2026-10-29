using System.CommandLine;
using System.CommandLine.Parsing;
using System.Diagnostics;

namespace Fors.Cli.Commands;

public class RunCommand : Command
{
  private readonly Argument<string> _file = new("file")
    { Description = $"the {FileExtensions.Source} or {FileExtensions.Compiled} file to run" };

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

  private readonly (Option<bool> Option, DumpKind Kind)[] _dumps;

  public RunCommand() : base("run", $"runs a {FileExtensions.Source} or {FileExtensions.Compiled} file")
  {
    Add(_file);
    Add(_tokens);
    Add(_ast);
    Add(_bytecode);
    SetAction(Run);

    _dumps = [(_tokens, DumpKind.Tokens), (_ast, DumpKind.Ast), (_bytecode, DumpKind.Bytecode)];

    Validators.Add(FlagValidator);
  }

  private int Run(ParseResult result)
  {
    var path = result.GetRequiredValue(_file);
    var isCompiled = path.EndsWith(FileExtensions.Compiled, StringComparison.OrdinalIgnoreCase);
    var dumpKind = _dumps.SingleOrDefault(dump => result.GetValue(dump.Option)).Kind;

    if (isCompiled)
    {
      return RunCompiled(path);
    }

    if (!Source.TryRead(path, out var source, out var error))
    {
      return ConsoleWriter.Fail(error);
    }

    return dumpKind switch
    {
      DumpKind.None => RunSource(source, path),
      DumpKind.Bytecode => DumpBytecode(source, path),
      DumpKind.Tokens => DumpTokens(Pipeline.Parse(source), path),
      DumpKind.Ast => DumpAst(Pipeline.Parse(source), path),
      _ => throw new UnreachableException($"unhandled dump kind: {dumpKind}")
    };
  }

  private static int RunCompiled(string path)
  {
    if (!Source.TryReadBytes(path, out var bytes, out var error))
    {
      return ConsoleWriter.Fail(error);
    }

    var result = Pipeline.RunBytecode(bytes, Console.Out, Console.Error);
    return result is { FileError: null, SourceName: { } sourceName }
      ? Finish(result.Diagnostics, sourceName)
      : ConsoleWriter.Fail($"{path}: {result.FileError}");
  }

  private static int RunSource(string source, string path)
  {
    var diagnostics = Pipeline.Run(source, Console.Out, Console.Error);
    return Finish(diagnostics, path);
  }

  private static int DumpBytecode(string source, string path)
  {
    var compiled = Pipeline.Compile(source);
    Dump.Bytecode(compiled.Disassembly);
    return Finish(compiled.Diagnostics, path);
  }

  private static int DumpTokens(Fors.Parsing.ParseResult parseResult, string path)
  {
    Dump.Tokens(parseResult.Tokens);
    return Finish(parseResult.Diagnostics, path);
  }

  private static int DumpAst(Fors.Parsing.ParseResult parseResult, string path)
  {
    Dump.Ast(parseResult.Program);
    return Finish(parseResult.Diagnostics, path);
  }

  private static int Finish(IReadOnlyList<Diagnostic> diagnostics, string path)
  {
    if (!diagnostics.Any())
    {
      return ExitCode.Success;
    }

    DiagnosticsReporter.Report(diagnostics, path);
    return ExitCode.Failure;
  }

  private void FlagValidator(CommandResult result)
  {
    var path = result.GetValue(_file);
    if (path is null)
    {
      return;
    }

    if (_dumps.Count(dump => result.GetValue(dump.Option)) > 1)
    {
      result.AddError("use only one of --tokens, --ast and --bytecode");
      return;
    }

    var isCompiled = path.EndsWith(FileExtensions.Compiled, StringComparison.OrdinalIgnoreCase);
    var dump = _dumps.SingleOrDefault(dump => result.GetValue(dump.Option));
    if (dump.Kind != DumpKind.None && isCompiled)
    {
      result.AddError($"{dump.Option.Name} is not supported for {FileExtensions.Compiled} files");
    }
  }
}
