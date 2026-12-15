using System.CommandLine;
using System.CommandLine.Parsing;

namespace Fors.Cli.Commands;

public class ForsCommand : RootCommand
{
  public ForsCommand() : base("The Fors programming language")
  {
    Add(new RunCommand());
    Add(new BuildCommand());
    Add(new NewCommand());
    Add(new FmtCommand());
    Add(new TestCommand());
    Add(new DocCommand());
    Add(new FetchCommand());
    Add(new UpdateCommand());
    Add(new AddCommand());
    Add(new RemoveCommand());
    Add(new SetupCommand());
    Add(new SelfCommand());
  }

  // The usage errors of a parsed command line: System.CommandLine's own and
  // the validators', and an unknown option among run's program arguments,
  // which only the whole command line can tell (a validator never sees
  // `--`): an argument for the program that starts with '-' goes after `--`.
  public static IReadOnlyList<string> UsageErrors(ParseResult parsed)
  {
    var errors = parsed.Errors.Select(e => e.Message).ToList();
    if (parsed.CommandResult.Command is RunCommand)
    {
      foreach (var token in parsed.Tokens.TakeWhile(t => t.Type != TokenType.DoubleDash))
      {
        if (token.Type == TokenType.Argument && token.Value.Length > 1 && token.Value.StartsWith('-'))
        {
          errors.Add($"Unrecognized command or argument '{token.Value}' "
                     + "(an argument for the program that starts with '-' goes after '--')");
        }
      }
    }

    return errors;
  }
}
