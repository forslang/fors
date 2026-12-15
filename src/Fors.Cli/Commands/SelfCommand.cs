using System.CommandLine;

namespace Fors.Cli.Commands;

// `fors self`: this installation of fors itself, as rustup's and uv's
// `self` are. `fors update` is the project's packages'.
public class SelfCommand : Command
{
  public SelfCommand() : base("self", "updates this installation of fors")
  {
    Add(new SelfUpdateCommand());
  }
}

// `fors self update [version] [--check]` (see SelfUpdate).
public class SelfUpdateCommand : Command
{
  private readonly Argument<string?> _version = new("version")
  {
    Description = "the version to install (the latest when left out; an older one goes back to it)",
    Arity = ArgumentArity.ZeroOrOne,
  };

  private readonly Option<bool> _check = new("--check")
  {
    Description = "only say whether there is a newer version",
  };

  public SelfUpdateCommand() : base("update", "installs the latest version of fors in place of this one")
  {
    Add(_version);
    Add(_check);
    SetAction(Run);
  }

  private int Run(ParseResult result)
  {
    Version? wanted = null;
    if (result.GetValue(_version) is { } given && !Version.TryParse(given.TrimStart('v'), out wanted))
    {
      return ConsoleWriter.Fail($"'{given}' isn't a version, such as 0.1.6");
    }

    if (SelfUpdate.OwnVersion is not { } own)
    {
      return ConsoleWriter.Fail("this fors doesn't know its own version");
    }

    using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
    // GitHub's API wants a User-Agent: the program's, nothing of the user's
    http.DefaultRequestHeaders.UserAgent.ParseAdd($"fors/{SelfUpdate.Show(own)}");
    var update = new SelfUpdate(http, SelfUpdate.Releases, Console.Out);
    if (result.GetValue(_check))
    {
      return update.Check(own);
    }

    if (SelfUpdate.InstallationOf(Environment.ProcessPath ?? "") is not { } current)
    {
      ConsoleWriter.Fail($"this fors wasn't installed from a release ({ConsoleWriter.FormatPath(AppContext.BaseDirectory)} "
                         + "isn't a fors-<version>-<system> folder), so it is left as it is");
      ConsoleWriter.WriteNote("update it the way it was installed: a build from the repository with git pull and "
                              + "dotnet publish, the container image by pulling a newer one");
      return ExitCode.Failure;
    }

    return update.Update(current, wanted, Environment.GetEnvironmentVariable("PATH") ?? "");
  }
}
