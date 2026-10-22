using System.Diagnostics.CodeAnalysis;

namespace Seblang.Cli;

public enum DumpKind
{
  None,
  Tokens,
  Ast,
  Bytecode,
}

public record Options(string File, DumpKind Kind)
{
  public static bool TryParse(string[] args, [NotNullWhen(true)] out Options? options,
    [NotNullWhen(false)] out string? error)
  {
    var dump = DumpKind.None;
    string? file = null;
    foreach (var arg in args)
    {
      if (arg.StartsWith("--"))
      {
        DumpKind? kind = arg[2..] switch
        {
          "tokens" => DumpKind.Tokens,
          "ast" => DumpKind.Ast,
          "bytecode" => DumpKind.Bytecode,
          _ => null
        };

        if (kind == null)
        {
          options = null;
          error = $"unknown option '{arg}'";
          return false;
        }

        if (dump != DumpKind.None)
        {
          options = null;
          error = "use only one of --tokens, --ast and --bytecode";
          return false;
        }

        dump = kind.Value;
      }
      else
      {
        if (!string.IsNullOrEmpty(file))
        {
          options = null;
          error = $"expected one file, got '{file}' and '{arg}'";
          return false;
        }

        file = arg;
      }
    }

    if (string.IsNullOrEmpty(file))
    {
      options = null;
      error = "no file given";
      return false;
    }

    options = new Options(file, dump);
    error = null;
    return true;
  }
}
