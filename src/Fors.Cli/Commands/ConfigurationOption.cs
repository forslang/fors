using System.CommandLine;

namespace Fors.Cli.Commands;

// `-c, --configuration debug|release`, for a native build, as dotnet's
// Debug and Release and cargo's profiles: debug unless release is asked
// for, on every command (as `dotnet build` and `cargo build`). Each has a
// folder of its own (build/debug, build/release in a project), so switching
// keeps both. And `--vm`, which runs on the VM instead: hidden, since
// programs are for running natively, but there for Fors's own development
// and for checking a package on both.
public static class ConfigurationOption
{
  public static Option<string> Create(NativeConfiguration byDefault)
  {
    var option = new Option<string>("--configuration", "-c")
    {
      Description = $"debug or release (the default is {Name(byDefault)})",
      DefaultValueFactory = _ => Name(byDefault),
    };
    option.AcceptOnlyFromAmong("debug", "release");
    return option;
  }

  public static Option<bool> CreateVm(string description) => new("--vm") { Description = description, Hidden = true };

  // `--target native|wasm`: what a build is for, an executable for this
  // computer (the default) or a WebAssembly module with its loader.
  public static Option<string> CreateTarget()
  {
    var option = new Option<string>("--target")
    {
      Description = "native (an executable, the default) or wasm (a WebAssembly module and its .mjs loader)",
      DefaultValueFactory = _ => "native",
    };
    option.AcceptOnlyFromAmong("native", "wasm");
    return option;
  }

  // A target named with --vm, which builds nothing.
  public static string? MisplacedTarget(System.CommandLine.Parsing.CommandResult result, Option<string> target,
    Option<bool> vm) =>
    result.GetResult(target) is { Implicit: false } && result.GetValue(vm)
      ? "--target is for builds, not with --vm"
      : null;

  public static NativeConfiguration Parse(string? value) =>
    value == "release" ? NativeConfiguration.Release : NativeConfiguration.Debug;

  public static string Name(NativeConfiguration configuration) =>
    configuration == NativeConfiguration.Release ? "release" : "debug";

  // A configuration named on a command that doesn't build natively.
  public static string? Misplaced(System.CommandLine.Parsing.CommandResult result, Option<string> option,
    Option<bool> vm) =>
    result.GetResult(option) is { Implicit: false } && result.GetValue(vm)
      ? "--configuration is for native builds, not with --vm"
      : null;
}
