namespace Fors.Runtime;

// What a value of the type `handle` refers to: a task, a scope or a channel
// of std.tasks, printed as <task>, <scope> or <channel>.
internal sealed class Handle(string kind, object target)
{
  public string Kind { get; } = kind;

  public object Target { get; } = target;
}
