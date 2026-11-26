namespace Fors.Runtime;

// A task: the program's main one (Root, no scope) or one started in a
// scope. Its waiting state is kept under the scheduler's lock.
internal sealed class TaskState(Scheduler scheduler, ScopeState? scope, CancellationTokenSource cancel)
{
  public Scheduler Scheduler { get; } = scheduler;

  // The scope it was started in; null for the program's main task.
  public ScopeState? Scope { get; } = scope;

  // Released when it is given the turn.
  public SemaphoreSlim Turn { get; } = new(0);

  // Waiting to be woken (as opposed to waiting in line for the turn).
  public bool Parked { get; set; }

  // Cancelled when the task is, or the scope it is in.
  public CancellationTokenSource Cancel { get; } = cancel;

  // The scopes whose code it is running, the innermost on top.
  public Stack<ScopeState> Scopes { get; } = new();

  // What cancels it where it is now: its innermost scope's token (cancelled
  // when the task is, and when a task of that scope fails), or its own.
  public CancellationToken Token => Scopes.TryPeek(out var scope) ? scope.Cancel.Token : Cancel.Token;

  // Once it has ended: its value, or how it failed (a RuntimeError with its
  // place, or a ProgramExit), or that it was cancelled.
  public bool Done { get; set; }

  public Value Result { get; set; }

  public Exception? Failure { get; set; }

  public bool Cancelled { get; set; }

  // Tasks waiting for it to end.
  public List<TaskState> Waiters { get; } = [];
}

// A scope: tasks started in it end before it does. The first failure among
// them (or of the code running the scope) cancels the others.
internal sealed class ScopeState(TaskState owner, CancellationTokenSource cancel)
{
  public TaskState Owner { get; } = owner;

  public CancellationTokenSource Cancel { get; } = cancel;

  // Tasks started in it that haven't ended.
  public int Live { get; set; }

  public Exception? Failure { get; set; }

  // Its code has finished and its tasks have ended: it starts no more.
  public bool Ended { get; set; }
}

// A channel: the messages sent and not yet received, in order.
internal sealed class Channel
{
  public Queue<Value> Messages { get; } = new();

  public bool Closed { get; set; }

  // At most this many messages (0 for no limit): sending waits while full.
  public int Capacity { get; init; }

  public bool Full => Capacity > 0 && Messages.Count >= Capacity;

  // Tasks waiting to receive (or for any of several channels).
  public List<TaskState> Receivers { get; } = [];

  // Tasks waiting for room to send.
  public List<TaskState> Senders { get; } = [];
}

// Thrown at a waiting point of a cancelled task, ending it; never a
// runtime error, so std.panics.recover doesn't stop it.
internal sealed class TaskCancelled : Exception;
