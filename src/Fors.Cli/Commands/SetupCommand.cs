using System.CommandLine;
using System.ComponentModel;
using System.Diagnostics;

namespace Fors.Cli.Commands;

// `fors setup`: checks what native builds need on this system (clang, and on
// Windows Visual Studio's C++ build tools, whose libraries it links with;
// for WebAssembly, wasm-ld), says what is there, and how to install what
// isn't. On macOS and Windows it offers to start the installers, as
// rustup-init does for Visual Studio; on Linux it prints the package
// manager's command for the person to run, since that needs sudo.
public class SetupCommand : Command
{
  private readonly Option<bool> _yes = new("--yes", "-y")
  {
    Description = "start the installers without asking (macOS and Windows)",
  };

  public SetupCommand() : base("setup", "checks what native builds need here, and says how to install what is missing")
  {
    Add(_yes);
    SetAction(Run);
  }

  private int Run(ParseResult result)
  {
    if (!NativeBuild.IsSupported)
    {
      return ConsoleWriter.Fail("native builds only work on Linux, macOS and Windows so far");
    }

    // finds clang in LLVM's usual folder on Windows, as builds do
    var unavailable = NativeBuild.Unavailable();
    var clang = NativeBuild.FindOnPath("clang");
    Report(clang is not null, clang is null ? "clang isn't installed" : $"clang: {ClangVersion(clang) ?? clang}");
    var msvc = !OperatingSystem.IsWindows() || NativeBuild.HasMsvcTools();
    if (OperatingSystem.IsWindows())
    {
      Report(msvc, msvc ? "Visual Studio's C++ build tools" : "Visual Studio's C++ build tools aren't installed");
    }

    var runtime = File.Exists(NativeBuild.PrebuiltRuntime) || NativeBuild.FindRuntime() is not null;
    Report(runtime, runtime ? "the runtime" : $"the runtime isn't next to fors ({NativeBuild.PrebuiltRuntime}): install Fors again");
    var wasm = WasmBuild.HasLinker();
    Report(wasm, wasm ? "wasm-ld, for --target wasm" : "wasm-ld isn't installed (only --target wasm needs it)", needed: false);

    var steps = Steps(clang is not null, msvc, wasm);
    Console.WriteLine();
    if (steps.Count == 0)
    {
      Console.WriteLine(unavailable is null ? "Native builds work here." : $"Native builds don't work here: {unavailable}.");
      return unavailable is null ? ExitCode.Success : ExitCode.Failure;
    }

    var required = clang is null || !msvc;
    Console.WriteLine(required ? "To build programs, install what is missing:" : "To build for WebAssembly too:");
    foreach (var step in steps)
    {
      Console.WriteLine($"  {step.Command}");
    }

    var startable = steps.Where(s => s.Start is not null).ToList();
    if (startable.Count > 0 && (result.GetValue(_yes) || Ask("Start it now?")))
    {
      foreach (var step in startable)
      {
        Console.WriteLine($"running {step.Command}");
        if (!Start(step.Start!))
        {
          return ExitCode.Failure;
        }
      }

      Console.WriteLine("When the installers are done, run `fors setup` again to check.");
    }

    return required ? ExitCode.Failure : ExitCode.Success;
  }

  // What to run to install what is missing: the command shown, and on
  // macOS and Windows the program and arguments to start it with.
  internal sealed record Step(string Command, string[]? Start);

  private static List<Step> Steps(bool clang, bool msvc, bool wasm)
  {
    if (OperatingSystem.IsMacOS())
    {
      // Xcode's command line tools bring clang; Apple's has no wasm-ld, which
      // Homebrew's lld does
      return
      [
        .. clang ? [] : new[] { new Step("xcode-select --install", ["xcode-select", "--install"]) },
        .. wasm ? [] : new[] { new Step("brew install lld (for --target wasm)", null) },
      ];
    }

    if (OperatingSystem.IsWindows())
    {
      var winget = NativeBuild.OnPath("winget");
      return
      [
        .. clang && wasm ? [] : new[] { WindowsStep(winget, LlvmPackage) },
        .. msvc ? [] : new[] { WindowsStep(winget, BuildToolsPackage) },
      ];
    }

    var osRelease = File.Exists("/etc/os-release") ? File.ReadAllText("/etc/os-release") : "";
    return clang && wasm ? [] : [new Step(LinuxCommand(osRelease), null)];
  }

  // LLVM (clang and lld) through winget.
  internal static readonly string[] LlvmPackage = ["install", "--id", "LLVM.LLVM", "--exact"];

  // Visual Studio's Build Tools with the C++ workload (the compiler's
  // libraries and the Windows SDK) through winget, its installer told what
  // to add and to show only its progress.
  internal static readonly string[] BuildToolsPackage =
  [
    "install", "--id", "Microsoft.VisualStudio.2022.BuildTools", "--exact", "--override",
    "--wait --passive --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended",
  ];

  private static Step WindowsStep(bool winget, string[] arguments) =>
    new("winget " + string.Join(' ', arguments.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)),
      winget ? ["winget", .. arguments] : null);

  // The command installing clang and lld with the package manager of the
  // distribution /etc/os-release names, by its ID or the ones it is like:
  // lld links WebAssembly, and native programs faster than the system's
  // linker (see NativeBuild.HasLld).
  public static string LinuxCommand(string osRelease)
  {
    var fields = osRelease.Split('\n')
      .Select(line => line.Split('=', 2))
      .Where(parts => parts.Length == 2)
      .ToDictionary(parts => parts[0].Trim(), parts => parts[1].Trim().Trim('"'), StringComparer.Ordinal);
    var ids = $"{fields.GetValueOrDefault("ID")} {fields.GetValueOrDefault("ID_LIKE")}"
      .Split(' ', StringSplitOptions.RemoveEmptyEntries);
    if (ids.Any(id => id is "debian" or "ubuntu"))
    {
      return "sudo apt install clang lld libc6-dev";
    }

    if (ids.Any(id => id is "fedora" or "rhel" or "centos"))
    {
      return "sudo dnf install clang lld";
    }

    if (ids.Any(id => id is "arch"))
    {
      return "sudo pacman -S clang lld";
    }

    if (ids.Any(id => id.StartsWith("opensuse", StringComparison.Ordinal) || id == "suse"))
    {
      return "sudo zypper install clang lld";
    }

    if (ids.Any(id => id is "alpine"))
    {
      return "sudo apk add clang lld musl-dev";
    }

    return "install clang and lld with your system's package manager";
  }

  private static void Report(bool there, string what, bool needed = true)
  {
    var terminal = !Console.IsOutputRedirected;
    var (mark, color) = there ? ("✓", ConsoleColor.Green) : needed ? ("✗", ConsoleColor.Red) : ("-", ConsoleColor.DarkGray);
    if (terminal)
    {
      Console.ForegroundColor = color;
    }

    Console.Write(mark);
    if (terminal)
    {
      Console.ResetColor();
    }

    Console.WriteLine($" {what}");
  }

  // clang's version line (`clang version 19.1.7`), or null.
  private static string? ClangVersion(string clang)
  {
    try
    {
      using var process = Process.Start(new ProcessStartInfo(clang, "--version")
      {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
      });
      if (process is null)
      {
        return null;
      }

      var first = process.StandardOutput.ReadLine();
      process.WaitForExit();
      return first?.Trim();
    }
    catch (Win32Exception)
    {
      return null;
    }
  }

  // Asks the person, when there is one at a terminal.
  private static bool Ask(string question)
  {
    if (Console.IsInputRedirected || Console.IsOutputRedirected)
    {
      return false;
    }

    Console.Write($"{question} [y/N] ");
    return Console.ReadLine()?.Trim().ToLowerInvariant() is "y" or "yes";
  }

  // Runs an installer with the console, waiting for it.
  private static bool Start(string[] command)
  {
    try
    {
      using var process = Process.Start(new ProcessStartInfo(command[0], command[1..]));
      process?.WaitForExit();
      if (process is { ExitCode: not 0 })
      {
        ConsoleWriter.Fail($"{command[0]} ended with {process.ExitCode}");
        return false;
      }

      return true;
    }
    catch (Win32Exception exception)
    {
      ConsoleWriter.Fail($"can't run {command[0]}: {exception.Message}");
      return false;
    }
  }
}
