using System.CommandLine;

namespace Fors.Cli.Commands;

// `-c, --configuration debug|release`, for a native build (with
// --experimental-llvm), as dotnet's Debug and Release and cargo's
// profiles: debug unless release is asked for, on every command (as
// `dotnet build` and `cargo build`). Each has a folder of its own
// (build/debug, build/release in a project), so switching keeps both.
public static class ConfigurationOption
{
  public static Option<string> Create(NativeConfiguration byDefault)
  {
    var option = new Option<string>("--configuration", "-c")
    {
      Description = $"with --experimental-llvm, debug or release (the default here is {Name(byDefault)})",
      DefaultValueFactory = _ => Name(byDefault),
      Hidden = true,
    };
    option.AcceptOnlyFromAmong("debug", "release");
    return option;
  }

  public static NativeConfiguration Parse(string? value) =>
    value == "release" ? NativeConfiguration.Release : NativeConfiguration.Debug;

  public static string Name(NativeConfiguration configuration) =>
    configuration == NativeConfiguration.Release ? "release" : "debug";

  // A configuration named on a command that doesn't build natively.
  public static string? Misplaced(System.CommandLine.Parsing.CommandResult result, Option<string> option,
    Option<bool> llvm) =>
    result.GetResult(option) is { Implicit: false } && !result.GetValue(llvm)
      ? "--configuration only applies with --experimental-llvm"
      : null;
}
