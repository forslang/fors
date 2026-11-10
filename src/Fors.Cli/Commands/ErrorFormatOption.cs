using System.CommandLine;

namespace Fors.Cli.Commands;

// `--error-format frame` (the default) draws each error around its source;
// `short` keeps one line per error, `file:line:col: error: message`, for
// scripts and tools that read the output.
public static class ErrorFormatOption
{
  public static Option<string> Create()
  {
    var option = new Option<string>("--error-format")
    {
      Description = "how errors are shown: frame (the default) or short",
      DefaultValueFactory = _ => "frame",
    };
    option.AcceptOnlyFromAmong("frame", "short");
    return option;
  }

  public static ErrorFormat Parse(string? value) => value == "short" ? ErrorFormat.Short : ErrorFormat.Frame;
}
