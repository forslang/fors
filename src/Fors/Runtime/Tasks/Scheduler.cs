namespace Fors.Runtime;

// Runs a program's tasks one at a time. Each task has a thread of its own
// (and a VM of its own), but only the one holding the turn runs Fors code;
// it gives the turn up when it waits (for a channel, a task, a scope's end,
// a timer) or does something that blocks outside the program (reading a
// socket or the console), and the turn passes to the task that has waited
// longest. So the VM, its values and its caches are never touched by two
// threads at once, and a program that doesn't wait on the outside world
// runs its tasks in the same order every time, which keeps tests
// reproducible. Native code runs tasks in parallel instead; since tasks
// share nothing that changes, both mean the same.
//
// Every task's waiting state, and that of scopes and channels, is kept under
// Lock.
internal sealed class Scheduler
{
  public readonly object Lock = new();

  private readonly Queue<TaskState> _ready = new();

  // The task holding the turn; null when none does (every task is waiting).
  private TaskState? _running;

  // Tasks doing something outside the program (they will want the turn
  // back), and timers that will wake a task.
  private int _outside;
  private int _timers;

  public Scheduler()
  {
    Root = new TaskState(this, null, new CancellationTokenSource());
    _running = Root;
  }

  // The program's own task: the one running its top-level code.
  public TaskState Root { get; }

  // Waits, giving the turn up, until `ready` (checked under the lock) holds.
  // `watch` and `unwatch` (under the lock) put the task where whatever it
  // waits for will wake it. When `cancellable`, a cancelled task stops
  // waiting by throwing TaskCancelled. Nothing left to wake it (every task
  // waiting, none outside, no timer) is a deadlock, a runtime error.
  public void WaitUntil(TaskState self, Func<bool> ready, bool cancellable = true, Action? watch = null,
    Action? unwatch = null)
  {
    using var registration = cancellable ? self.Token.Register(() => Wake(self)) : default;
    while (true)
    {
      lock (Lock)
      {
        if (ready())
        {
          return;
        }

        if (cancellable && self.Token.IsCancellationRequested)
        {
          throw new TaskCancelled();
        }

        if (_ready.Count == 0 && _outside == 0 && _timers == 0)
        {
          throw new RuntimeError("every task is waiting for another, so none can go on (a deadlock)");
        }

        watch?.Invoke();
        self.Parked = true;
        HandOff();
      }

      self.Turn.Wait();
      if (unwatch is not null)
      {
        lock (Lock)
        {
          unwatch();
        }
      }
    }
  }

  // A task that is waiting goes back in line for the turn.
  public void Wake(TaskState task)
  {
    lock (Lock)
    {
      if (task.Parked)
      {
        task.Parked = false;
        MakeReady(task);
      }
    }
  }

  // Wakes the task once the time has passed, `fired` being called (under
  // the lock) first; a timer counts as something that will wake a task, so
  // waiting for one is no deadlock. Disposing of
  // what it gives stops the timer if it hasn't fired.
  public IDisposable WakeLater(TaskState task, TimeSpan after, Action? fired = null)
  {
    lock (Lock)
    {
      _timers++;
    }

    var done = 0;
    void Fire()
    {
      if (Interlocked.Exchange(ref done, 1) == 0)
      {
        lock (Lock)
        {
          _timers--;
          fired?.Invoke();
        }

        Wake(task);
      }
    }

    void Stop()
    {
      if (Interlocked.Exchange(ref done, 1) == 0)
      {
        lock (Lock)
        {
          _timers--;
        }
      }
    }

    var timer = new Timer(_ => Fire(), null, after < TimeSpan.Zero ? TimeSpan.Zero : after, Timeout.InfiniteTimeSpan);
    return new Stopper(() =>
    {
      timer.Dispose();
      Stop();
    });
  }

  private sealed class Stopper(Action stop) : IDisposable
  {
    public void Dispose() => stop();
  }

  // A new task: it waits for its first turn.
  public void Start(TaskState task)
  {
    lock (Lock)
    {
      MakeReady(task);
    }
  }

  // Called on a new task's thread before it runs anything.
  public static void WaitForFirstTurn(TaskState task) => task.Turn.Wait();

  // A task that has ended gives the turn up for good.
  public void Finish()
  {
    lock (Lock)
    {
      HandOff();
    }
  }

  // Runs `work`, which blocks outside the program, without the turn, so
  // other tasks go on meanwhile; then waits for the turn again.
  public T Outside<T>(TaskState self, Func<T> work)
  {
    lock (Lock)
    {
      _outside++;
      HandOff();
    }

    try
    {
      return work();
    }
    finally
    {
      var wait = false;
      lock (Lock)
      {
        _outside--;
        if (_running is null)
        {
          _running = self;
        }
        else
        {
          _ready.Enqueue(self);
          wait = true;
        }
      }

      if (wait)
      {
        self.Turn.Wait();
      }
    }
  }

  // Runs `work` holding the turn, as a task would, so no Fors code runs
  // meanwhile: hot reload's swap. It waits for the task running to wait.
  public void WithTurn(Action work)
  {
    var waiter = new TaskState(this, null, new CancellationTokenSource());
    lock (Lock)
    {
      MakeReady(waiter);
    }

    waiter.Turn.Wait();
    try
    {
      work();
    }
    finally
    {
      lock (Lock)
      {
        HandOff();
      }
    }
  }

  private void MakeReady(TaskState task)
  {
    if (_running is null)
    {
      _running = task;
      task.Turn.Release();
    }
    else
    {
      _ready.Enqueue(task);
    }
  }

  private void HandOff()
  {
    if (_ready.TryDequeue(out var next))
    {
      _running = next;
      next.Turn.Release();
    }
    else
    {
      _running = null;
    }
  }
}
