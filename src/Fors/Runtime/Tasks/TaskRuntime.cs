using System.Runtime.ExceptionServices;

namespace Fors.Runtime;

// std.tasks' side of one VM: the task it runs, and what the std.system
// natives std.tasks is written over do. Each is called on the VM's own
// thread, by the task holding the turn.
internal sealed class TaskRuntime(Scheduler scheduler, TaskState task, VirtualMachine vm)
{
  // A task's thread runs little C# of its own (the VM keeps Fors code's
  // stack in an array), so a modest stack is plenty.
  private const int ThreadStack = 16 * 1024 * 1024;

  public Scheduler Scheduler { get; } = scheduler;

  public TaskState Task { get; } = task;

  public static TaskRuntime ForRoot(VirtualMachine vm)
  {
    var scheduler = new Scheduler();
    return new TaskRuntime(scheduler, scheduler.Root, vm);
  }

  // Runs `body` with a new scope, then waits for every task started in it.
  // The first failure, of a task or of the body, cancels the rest and is
  // what the scope ends with.
  public Value Scope(Value body)
  {
    var scope = new ScopeState(Task, CancellationTokenSource.CreateLinkedTokenSource(Task.Token));
    Task.Scopes.Push(scope);
    var result = Value.None;
    Exception? bodyFailure = null;
    try
    {
      result = vm.CallFunction(body, [Value.FromHandle(new Handle("scope", scope))]);
    }
    catch (Exception ex) when (IsFailure(ex))
    {
      bodyFailure = ex;
    }
    finally
    {
      Task.Scopes.Pop();
    }

    if (bodyFailure is not null)
    {
      lock (Scheduler.Lock)
      {
        if (bodyFailure is not TaskCancelled)
        {
          scope.Failure ??= bodyFailure;
        }
      }

      scope.Cancel.Cancel();
    }

    // Waiting for its tasks can find every task waiting (a deadlock among
    // them); then they are cancelled, and that is what the scope ends with.
    while (true)
    {
      try
      {
        Scheduler.WaitUntil(Task, () => scope.Live == 0, cancellable: false);
        break;
      }
      catch (RuntimeError deadlock)
      {
        lock (Scheduler.Lock)
        {
          scope.Failure ??= deadlock;
        }

        scope.Cancel.Cancel();
      }
    }

    lock (Scheduler.Lock)
    {
      scope.Ended = true;
    }

    scope.Cancel.Dispose();
    if (scope.Failure is { } failure)
    {
      ExceptionDispatchInfo.Throw(failure);
    }

    if (bodyFailure is not null)
    {
      ExceptionDispatchInfo.Throw(bodyFailure);
    }

    return result;
  }

  // Starts `work` as a task of the scope, `at` being where.
  public Value Spawn(Value scopeHandle, Value work, Span at)
  {
    var scope = Target<ScopeState>(scopeHandle, "scope");
    lock (Scheduler.Lock)
    {
      if (scope.Ended)
      {
        throw new RuntimeError("this scope has ended, so it can't start a task");
      }

      scope.Live++;
    }

    var child = new TaskState(Scheduler, scope, CancellationTokenSource.CreateLinkedTokenSource(scope.Cancel.Token));
    var childVm = vm.ForTask(child, at);
    var thread = new Thread(() => RunChild(child, childVm, work), ThreadStack) { IsBackground = true };
    thread.Start();
    Scheduler.Start(child);
    return Value.FromHandle(new Handle("task", child));
  }

  private static void RunChild(TaskState child, VirtualMachine childVm, Value work)
  {
    Scheduler.WaitForFirstTurn(child);
    var result = Value.None;
    Exception? failure = null;
    var cancelled = false;
    try
    {
      result = childVm.RunTask(work);
    }
    catch (TaskCancelled)
    {
      cancelled = true;
    }
    catch (Exception ex)
    {
      // a RuntimeError carrying its place, a ProgramExit, or a bug of the
      // VM's, passed on rather than lost on this thread
      failure = ex;
    }

    var scheduler = child.Scheduler;
    var scope = child.Scope!;
    var cancelScope = false;
    lock (scheduler.Lock)
    {
      child.Done = true;
      child.Result = result;
      child.Failure = failure;
      child.Cancelled = cancelled;
      scope.Live--;
      if (failure is not null && scope.Failure is null)
      {
        scope.Failure = failure;
        cancelScope = true;
      }

      foreach (var waiter in child.Waiters)
      {
        scheduler.Wake(waiter);
      }

      scheduler.Wake(scope.Owner);
    }

    if (cancelScope)
    {
      scope.Cancel.Cancel();
    }

    child.Cancel.Dispose();
    scheduler.Finish();
  }

  // Waits for the task to end and gives its value; a failure it ended with
  // is passed on.
  public Value Wait(Value taskHandle)
  {
    var other = Target<TaskState>(taskHandle, "task");
    Scheduler.WaitUntil(Task, () => other.Done,
      watch: () => other.Waiters.Add(Task), unwatch: () => other.Waiters.Remove(Task));
    if (other.Failure is { } failure)
    {
      ExceptionDispatchInfo.Throw(failure);
    }

    return other.Cancelled ? throw new TaskCancelled() : other.Result;
  }

  // Waits for the task to end, at most the time given: whether it did.
  public bool WaitFor(Value taskHandle, long nanoseconds)
  {
    var other = Target<TaskState>(taskHandle, "task");
    var timedOut = false;
    using var timer = Scheduler.WakeLater(Task, TimeSpan.FromTicks(Math.Max(0, nanoseconds) / 100),
      () => timedOut = true);
    Scheduler.WaitUntil(Task, () => other.Done || timedOut,
      watch: () => other.Waiters.Add(Task), unwatch: () => other.Waiters.Remove(Task));
    lock (Scheduler.Lock)
    {
      return other.Done;
    }
  }

  // Cancels the task: it stops at its next waiting point.
  public static void Cancel(Value taskHandle)
  {
    var other = Target<TaskState>(taskHandle, "task");
    lock (other.Scheduler.Lock)
    {
      if (other.Done)
      {
        return;
      }
    }

    other.Cancel.Cancel();
  }

  public static Value NewChannel() => Value.FromHandle(new Handle("channel", new Channel()));

  public void Send(Value channelHandle, Value message)
  {
    var channel = Target<Channel>(channelHandle, "channel");
    lock (Scheduler.Lock)
    {
      if (channel.Closed)
      {
        throw new RuntimeError("can't send on a closed channel");
      }

      channel.Messages.Enqueue(message);
      foreach (var receiver in channel.Receivers)
      {
        Scheduler.Wake(receiver);
      }
    }
  }

  // The next message, as a list of one, or an empty list once the channel
  // is closed and every message has been received.
  public Value Receive(Value channelHandle)
  {
    var channel = Target<Channel>(channelHandle, "channel");
    Scheduler.WaitUntil(Task, () => channel.Messages.Count > 0 || channel.Closed,
      watch: () => channel.Receivers.Add(Task), unwatch: () => channel.Receivers.Remove(Task));
    lock (Scheduler.Lock)
    {
      return channel.Messages.TryDequeue(out var message) ? Value.List([message]) : Value.List([]);
    }
  }

  public void Close(Value channelHandle)
  {
    var channel = Target<Channel>(channelHandle, "channel");
    lock (Scheduler.Lock)
    {
      channel.Closed = true;
      foreach (var receiver in channel.Receivers)
      {
        Scheduler.Wake(receiver);
      }
    }
  }

  // Waits the time given, letting other tasks run; a waiting point.
  public void Sleep(long nanoseconds)
  {
    var done = false;
    using var timer = Scheduler.WakeLater(Task, TimeSpan.FromTicks(nanoseconds / 100), () => done = true);
    Scheduler.WaitUntil(Task, () => done);
  }

  // Runs something that blocks outside the program (a socket, the console)
  // without the turn.
  public T Outside<T>(Func<T> work) => Scheduler.Outside(Task, work);

  private static T Target<T>(Value handle, string kind) where T : class =>
    handle.AsHandle is { Target: T target } h && h.Kind == kind
      ? target
      : throw new RuntimeError($"expected a {kind}, found a {handle.AsHandle.Kind}");

  private static bool IsFailure(Exception ex) =>
    ex is RuntimeError or ProgramExit or TaskCancelled or OverflowException or DivideByZeroException
      or InsufficientExecutionStackException or OutOfMemoryException;
}
