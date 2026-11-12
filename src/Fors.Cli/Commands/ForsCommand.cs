using System.CommandLine;

namespace Fors.Cli.Commands;

public class ForsCommand : RootCommand
{
  public ForsCommand() : base("The Fors programming language")
  {
    Add(new RunCommand());
    Add(new BuildCommand());
    Add(new NewCommand());
    Add(new FmtCommand());
  }
}
