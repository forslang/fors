namespace Fors.Tests;

// std.tasks on the VM: scopes, tasks, channels, failures and cancelling.
// Tasks take turns (see Scheduler), so a program that doesn't wait on the
// outside world prints the same every time.
public class TaskTests
{
  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run("use std.tasks\nuse std.time.durations\nuse std.panics\n" + source, output);
    Assert.Empty(errors);
    return output.ToString();
  }

  private static Diagnostic Fails(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run("use std.tasks\nuse std.time.durations\n" + source, output);
    return Assert.Single(errors);
  }

  // Running side by side

  // A for over a receiver reads its messages until the channel is closed
  // and empty, as a for over `tasks.messages(receiver)` does: continue and
  // break work, and a pattern takes a message apart.
  [Fact]
  public void AForOverAReceiver_ReadsItsMessages()
  {
    Assert.Equal("[10, 20, 30]\na\nc\n3\n", Run("""
      tasks.channel() -> (jobs, inbox)
      tasks.scope(fn(scope) {
        scope >> tasks.spawn(fn() { inbox >> for n { n * 10 } }) -> worker
        1..=3 >> for n { jobs >> tasks.send(n) }
        jobs >> tasks.close
        worker >> tasks.wait
      }) >> print
      tasks.channel() -> (out, letters)
      ["a", "b", "c", "d"] >> for l { out >> tasks.send(l) }
      out >> tasks.close
      letters >> for l {
        if l == "b" { continue }
        if l == "d" { break }
        l >> print
      }
      tasks.channel() -> (pairs_out, pairs)
      pairs_out >> tasks.send((1, 2))
      pairs_out >> tasks.close
      pairs >> for (a, b) { a + b } >> std.lists.sum >> print
      """));
  }

  [Fact]
  public void Map_GivesTheResultsInOrder()
  {
    Assert.Equal("[1, 4, 9, 16]\n", Run("[1, 2, 3, 4] >> tasks.map(fn(n: int): int { n * n }) >> print"));
  }

  [Fact]
  public void Map_OfNothing_IsEmpty()
  {
    Assert.Equal("[]\n", Run("[] -> xs: [int]\nxs >> tasks.map(fn(n: int): int { n }) >> print"));
  }

  [Fact]
  public void Both_GivesBothResults()
  {
    Assert.Equal("2 two\n", Run("""
      tasks.both(fn() { 1 + 1 }, fn() { "two" }) -> (a, b)
      "{a} {b}" >> print
      """));
  }

  [Fact]
  public void ASpawnedTask_IsWaitedFor()
  {
    Assert.Equal("30\n", Run("""
      tasks.scope(fn(s) {
        s >> tasks.spawn(fn() { 10 }) -> a
        s >> tasks.spawn(fn() { 20 }) -> b
        (a >> tasks.wait) + (b >> tasks.wait)
      }) >> print
      """));
  }

  [Fact]
  public void AScope_WaitsForTasksNobodyWaitedFor()
  {
    Assert.Equal("ending\nfrom the task\nafter\n", Run("""
      tasks.scope(fn(s) {
        s >> tasks.spawn(fn() {
          durations.milliseconds(20) >> durations.sleep
          "from the task" >> print
        }) -> _
        "ending" >> print
      })
      "after" >> print
      """));
  }

  [Fact]
  public void TasksTakeTurns_AtWaitingPoints()
  {
    // the main task sends everything before it waits, then the tasks run in
    // the order they were started
    Assert.Equal("a 1\na 2\nb 1\nb 2\n", Run("""
      tasks.channel() -> (to_a, from_main_a)
      tasks.channel() -> (to_b, from_main_b)
      tasks.scope(fn(s) {
        s >> tasks.spawn(fn() { from_main_a >> tasks.messages >> for n { "a {n}" >> print } }) -> _
        s >> tasks.spawn(fn() { from_main_b >> tasks.messages >> for n { "b {n}" >> print } }) -> _
        to_a >> tasks.send(1)
        to_b >> tasks.send(1)
        to_a >> tasks.send(2)
        to_b >> tasks.send(2)
        to_a >> tasks.close
        to_b >> tasks.close
      })
      """));
  }

  [Fact]
  public void TasksInsideTasks_Work()
  {
    Assert.Equal("[[1, 2], [2, 4], [3, 6]]\n", Run("""
      [1, 2, 3] >> tasks.map(fn(n: int): [int] { [1, 2] >> tasks.map(fn(m: int): int { n * m }) }) >> print
      """));
  }

  [Fact]
  public void ATaskReadsTheProgramsImmutableGlobals()
  {
    Assert.Equal("[11, 12]\n", Run("""
      10 -> base
      fn add(n: int): int { base + n }
      [1, 2] >> tasks.map(add) >> print
      """));
  }

  // Channels

  [Fact]
  public void Messages_ComeOutInTheOrderSent()
  {
    Assert.Equal("10\n20\n30\n", Run("""
      tasks.channel() -> (tx, rx)
      tasks.scope(fn(s) {
        s >> tasks.spawn(fn() {
          1..=3 >> for i { tx >> tasks.send(i * 10) }
          tx >> tasks.close
        }) -> _
        rx >> tasks.messages >> for m { m >> print }
      })
      """));
  }

  [Fact]
  public void Receive_GivesNone_OnceClosedAndEmpty()
  {
    Assert.Equal("1\nnone\n", Run("""
      tasks.channel() -> (tx, rx)
      tx >> tasks.send(1)
      tx >> tasks.close
      rx >> tasks.receive >> print
      rx >> tasks.receive >> print
      """));
  }

  [Fact]
  public void SendingOnAClosedChannel_IsAnError()
  {
    var error = Fails("""
      tasks.channel() -> (tx, rx)
      tx >> tasks.close
      tx >> tasks.send(1)
      """);

    Assert.Equal("can't send on a closed channel", error.Message);
  }

  [Fact]
  public void ATaskOwningState_AnswersRequests()
  {
    Assert.Equal("visits: 3\n", Run("""
      enum Counter { Hit, Count(reply: tasks.Sender[int]) }

      fn counter(inbox: tasks.Receiver[Counter]) {
        0 -> mut hits
        inbox >> tasks.messages >> for message {
          message >> match {
            Hit { hits + 1 => hits }
            Count(reply) { reply >> tasks.send(hits) }
          }
        }
      }

      tasks.channel() -> (to_counter, inbox)
      tasks.scope(fn(s) {
        s >> tasks.spawn(fn() { inbox >> counter }) -> _
        1..=3 >> for _ { to_counter >> tasks.send(Hit) }
        to_counter >> tasks.ask(fn(reply) { Count(reply: reply) }) -> hits
        "visits: {hits}" >> print
        to_counter >> tasks.close
      })
      """));
  }

  [Fact]
  public void WorkersShareAQueue()
  {
    Assert.Equal("10\n", Run("""
      tasks.channel() -> (jobs, queue)
      tasks.channel() -> (results, done)
      tasks.scope(fn(s) {
        1..=3 >> for _ {
          s >> tasks.spawn(fn() { queue >> tasks.messages >> for job { results >> tasks.send(job) } }) -> _
        }
        1..=4 >> for n { jobs >> tasks.send(n) }
        jobs >> tasks.close
        1..=4 >> for _ { done >> tasks.receive ?? 0 } >> std.lists.sum >> print
      })
      """));
  }

  // Failures

  [Fact]
  public void AFailingTask_FailsTheScope_WithItsError()
  {
    Assert.Equal("Err(Panic(message: \"division by zero\", file: \"\", line: 4, column: 24))\n", Run("""
      fn boom(n: int): int { 10 / n }
      panics.recover(fn() { [1, 0, 2] >> tasks.map(boom) }) >> print
      """));
  }

  [Fact]
  public void AFailingTask_EndsTheProgram_AtItsPlace()
  {
    var error = Fails("""
      fn boom(n: int): int { 10 / n }
      [1, 0] >> tasks.map(boom) >> print
      """);

    Assert.Equal("division by zero", error.Message);
    Assert.Equal((3, 24), (error.Span.Start.Line, error.Span.Start.Column));
  }

  [Fact]
  public void AFailingTask_CancelsItsSiblings()
  {
    Assert.Equal("Err(division by zero)\nthe waiting task never printed\n", Run("""
      tasks.channel() -> (tx, rx)
      panics.recover(fn() {
        tasks.both(fn() {
          rx >> tasks.receive
          "received" >> print
        }, fn() { 1 / 0 })
      }) >> match { Ok(_) { "ok" } Err(p) { "Err({p.message})" } } >> print
      "the waiting task never printed" >> print
      """));
  }

  [Fact]
  public void AFailureInTheScopesBody_CancelsItsTasks()
  {
    Assert.Equal("Err(division by zero)\n", Run("""
      panics.recover(fn() {
        tasks.scope(fn(s) {
          s >> tasks.spawn(fn() {
            durations.seconds(30) >> durations.sleep
            "never" >> print
          }) -> _
          1 / 0
        })
      }) >> match { Ok(_) { "ok" } Err(p) { "Err({p.message})" } } >> print
      """));
  }

  [Fact]
  public void AFailedAssert_InATask_KeepsItsValues()
  {
    var output = new StringWriter { NewLine = "\n" };
    var result = Pipeline.Test("""
      use std.tasks
      test "in a task" {
        [1] >> tasks.map(fn(n: int) { n >> assert_eq(2) }) -> _
      }
      """, null);

    var test = Assert.Single(result.Tests);
    Assert.Equal("assert_eq failed", test.Failure?.Message);
    Assert.Equal(("1", "2"), (test.Actual, test.Expected));
  }

  [Fact]
  public void Exit_InATask_EndsTheProgram()
  {
    var output = new StringWriter { NewLine = "\n" };
    int? code = null;
    var errors = Pipeline.Run("""
      use std.tasks
      [1, 2] >> tasks.map(fn(n: int): int { if n == 2 { 3 >> exit } else { n } }) -> _
      "never" >> print
      """, output, exited: c => code = c);

    Assert.Empty(errors);
    Assert.Equal(3, code);
    Assert.Equal("", output.ToString());
  }

  [Fact]
  public void EveryTaskWaiting_IsADeadlock()
  {
    var error = Fails("""
      tasks.channel() -> (tx, rx)
      tasks.both(fn() { rx >> tasks.receive }, fn() { rx >> tasks.receive }) -> _
      """);

    Assert.Contains("deadlock", error.Message);
  }

  [Fact]
  public void StartingATaskInAnEndedScope_IsAnError()
  {
    var error = Fails("""
      tasks.scope(fn(s) { s }) -> ended
      ended >> tasks.spawn(fn() { 1 }) -> _
      """);

    Assert.Equal("this scope has ended, so it can't start a task", error.Message);
  }

  // Timeouts and cancelling

  [Fact]
  public void Timeout_GivesTheValue_WhenInTime()
  {
    Assert.Equal("42\n", Run("tasks.timeout(durations.seconds(5), fn() { 42 }) >> print"));
  }

  [Fact]
  public void Timeout_GivesNone_AndCancelsTheWork()
  {
    Assert.Equal("none\n", Run("""
      tasks.timeout(durations.milliseconds(30), fn() {
        durations.seconds(30) >> durations.sleep
        "never" >> print
        1
      }) >> print
      """));
  }

  [Fact]
  public void Cancel_StopsATaskAtItsNextWaitingPoint()
  {
    Assert.Equal("started\ndone\n", Run("""
      tasks.channel() -> (tx, rx)
      tasks.scope(fn(s) {
        s >> tasks.spawn(fn() {
          "started" >> print
          rx >> tasks.receive
          "never" >> print
        }) -> task
        durations.milliseconds(10) >> durations.sleep
        task >> tasks.cancel
      })
      "done" >> print
      """));
  }

  // Mut globals

  private static List<string> Errors(string source) =>
    [.. Pipeline.Compile("use std.tasks\n" + source).Diagnostics.Select(d => d.Message)];

  [Fact]
  public void ATaskReadingAMutGlobal_IsAnError()
  {
    Assert.Equal(["a task can't use the mut global 'hits'"], Errors("""
      0 -> mut hits
      [1] >> tasks.map(fn(n: int): int { n + hits }) -> _
      """));
  }

  [Fact]
  public void AFunctionATaskRuns_IsFollowed()
  {
    Assert.Equal(["a task can't use the mut global 'hits'"], Errors("""
      0 -> mut hits
      fn deeper(): int { hits }
      fn work(n: int): int { n + deeper() }
      [1] >> tasks.map(work) -> _
      """));
  }

  [Fact]
  public void AChangeInATask_IsAnError_ReadAndWritten()
  {
    Assert.Equal(["a task can't use the mut global 'hits'", "a task can't use the mut global 'hits'"], Errors("""
      0 -> mut hits
      tasks.scope(fn(s) { s >> tasks.spawn(fn() { hits + 1 => hits }) -> _ })
      """));
  }

  [Fact]
  public void AFunctionValue_IsCoveredToo_SinceATaskCouldCallIt()
  {
    var errors = Errors("""
      0 -> mut hits
      fn read(): int { hits }
      read -> f
      tasks.scope(fn(s) { s >> tasks.spawn(f) -> _ })
      """);

    Assert.Equal(["this program runs tasks, so code a task could run can't use the mut global 'hits'"], errors);
  }

  [Fact]
  public void AnImpl_IsCoveredToo()
  {
    Assert.Single(Errors("""
      0 -> mut hits
      struct P: Ordered { x: int }
      trait Show { fn show(value: Self): string }
      impl Show for P { fn show(p: P): string { "{p.x}{hits}" } }
      [P(x: 1)] >> tasks.map(fn(p: P): string { p >> show }) -> _
      """));
  }

  [Fact]
  public void TopLevelCode_AndFunctionsItCalls_MayUseMutGlobals()
  {
    Assert.Empty(Errors("""
      0 -> mut hits
      fn bump() { hits + 1 => hits }
      bump()
      hits + 1 => hits
      [1] >> tasks.map(fn(n: int): int { n * 2 }) -> _
      """));
  }

  [Fact]
  public void AProgramWithoutTasks_KeepsItsLambdas()
  {
    var errors = Pipeline.Compile("""
      0 -> mut hits
      [1] >> std.lists.map(fn(n: int): int { n + hits }) -> _
      """).Diagnostics;

    Assert.Empty(errors);
  }

  [Fact]
  public void ImmutableGlobals_AreFine()
  {
    Assert.Empty(Errors("""
      10 -> base
      [1] >> tasks.map(fn(n: int): int { n + base }) -> _
      """));
  }

  // Printing

  [Fact]
  public void Handles_PrintAsWhatTheyAre()
  {
    Assert.Equal("Sender(handle: <channel>)\n", Run("tasks.channel() -> (tx, rx)\ntx >> print"));
  }

  // Bounded channels and select

  // Sending on a full bounded channel waits for a receiver to make room,
  // so the sender runs at most `capacity` messages ahead.
  [Fact]
  public void ABoundedChannel_MakesASenderWait()
  {
    Assert.Equal("sent 1\nsent 2\ngot 1\ngot 2\nsent 3\nsent 4\ngot 3\ngot 4\nsent 5\ngot 5\n[1, 2, 3, 4, 5]\n", Run("""
      tasks.bounded(2) -> (out, inbox)
      tasks.scope(fn(scope) {
        scope >> tasks.spawn(fn() {
          1..=5 >> for n {
            out >> tasks.send(n)
            "sent {n}" >> print
          }
          out >> tasks.close
        }) -> _
        inbox >> for n {
          "got {n}" >> print
          n
        }
      }) >> print
      """));
  }

  [Fact]
  public void ABoundedChannel_HoldsAtLeastOneMessage()
  {
    Assert.Equal("a bounded channel holds at least one message, not 0",
      Fails("tasks.bounded(0) -> (out, inbox)").Message);
  }

  // A sender waiting on a full channel that nothing will read is a deadlock,
  // and closing a channel stops a sender waiting on it with an error.
  [Fact]
  public void AFullChannelNothingReads_IsADeadlock()
  {
    Assert.Equal("every task is waiting for another, so none can go on (a deadlock)", Fails("""
      tasks.bounded(1) -> (out, inbox)
      out >> tasks.send(1)
      out >> tasks.send(2)
      """).Message);
  }

  [Fact]
  public void Select_TakesTheFirstReadyChoiceInTheList()
  {
    Assert.Equal("b\n1\nclosed\n", Run("""
      tasks.channel() -> (a_out, a_in)
      tasks.channel() -> (b_out, b_in)
      tasks.channel() -> (c_out, c_in)
      b_out >> tasks.send("b")
      c_out >> tasks.send(1)
      tasks.select([
        a_in >> tasks.on(fn(m) { m ?? "a closed" }),
        b_in >> tasks.on(fn(m) { m ?? "b closed" }),
      ]) >> print
      tasks.select([
        b_in >> tasks.on(fn(_) { 0 }),
        c_in >> tasks.on(fn(n) { n ?? -1 }),
      ]) >> print
      a_out >> tasks.close
      tasks.select([a_in >> tasks.on(fn(m) { m ?? "closed" })]) >> print
      """));
  }

  [Fact]
  public void Select_WaitsForAMessageFromAnotherTask()
  {
    Assert.Equal("late\n", Run("""
      tasks.channel() -> (out, inbox)
      tasks.channel() -> (never, unused)
      tasks.scope(fn(scope) {
        scope >> tasks.spawn(fn() {
          durations.milliseconds(5) >> durations.sleep
          out >> tasks.send("late")
        }) -> _
        tasks.select([
          unused >> tasks.on(fn(_) { "wrong" }),
          inbox >> tasks.on(fn(m) { m ?? "closed" }),
        ])
      }) >> print
      never >> tasks.close
      """));
  }

  [Fact]
  public void Select_GivesTheSoonestAfter_WhenNothingIsReady()
  {
    Assert.Equal("short\nquick\n", Run("""
      tasks.channel() -> (out, inbox)
      tasks.select([
        inbox >> tasks.on(fn(_) { "message" }),
        tasks.after(durations.milliseconds(50), fn() { "long" }),
        tasks.after(durations.milliseconds(5), fn() { "short" }),
      ]) >> print
      tasks.select([tasks.after(durations.milliseconds(1), fn() { "quick" })]) >> print
      out >> tasks.close
      """));
  }

  [Fact]
  public void Select_WithNothingToWaitFor_IsAnError()
  {
    Assert.Equal("tasks.select needs something to wait for",
      Fails("[] -> choices: [tasks.Choice[int]]\ntasks.select(choices) >> print").Message);
  }

  [Fact]
  public void Select_InALoop_ServesSeveralChannelsUntilStopped()
  {
    Assert.Equal("(15, 2)\n", Run("""
      enum Event { Job(int), Note, Stop }
      tasks.channel() -> (jobs, queue)
      tasks.channel() -> (notes, noted)
      tasks.channel() -> (stop, stopped)
      tasks.scope(fn(scope) {
        scope >> tasks.spawn(fn() {
          0 -> mut total
          0 -> mut seen
          while true {
            tasks.select([
              stopped >> tasks.on(fn(_) { Stop }),
              queue >> tasks.on(fn(job) { Job(job ?? 0) }),
              noted >> tasks.on(fn(_) { Note }),
            ]) >> match {
              Job(n) { total + n => total }
              Note { seen + 1 => seen }
              Stop { break }
            }
          }
          (total, seen)
        }) -> worker
        1..=5 >> for n { jobs >> tasks.send(n) }
        notes >> tasks.send(none)
        notes >> tasks.send(none)
        durations.milliseconds(5) >> durations.sleep
        stop >> tasks.send(none)
        worker >> tasks.wait
      }) >> print
      """));
  }
}

