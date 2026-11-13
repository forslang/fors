using System.Diagnostics;

namespace Fors.Runtime.Natives;

// std.system: the operating system's primitives, which only the standard
// library may use; the friendly APIs (std.time, std.io, std.env) are written
// in Fors on top of them. Each is a few lines over .NET here, and would be
// one function of a native back end's runtime.
internal static class SystemCalls
{
  private const string Module = Modules.System;

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    Native("clock_nanoseconds", 0, (_, _) =>
      Value.Int((DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100)),

    // Never goes back, unlike the clock, which can be set: for measuring.
    Native("monotonic_nanoseconds", 0, (_, _) =>
      Value.Int((long)((Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency))),

    Native("utc_offset_seconds", 0, (_, _) =>
      Value.Int((long)TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow).TotalSeconds)),

    Native("sleep_nanoseconds", 1, (_, arguments) =>
    {
      var nanoseconds = arguments[0].AsInt;
      if (nanoseconds < 0)
      {
        throw new RuntimeError($"can't sleep a negative time, {nanoseconds} nanoseconds");
      }

      Thread.Sleep(TimeSpan.FromTicks(nanoseconds / 100));
      return Value.None;
    }),

    Native("environment", 1, (_, arguments) =>
      Environment.GetEnvironmentVariable(arguments[0].AsString) is { } value ? Value.String(value) : Value.None),

    Native("arguments", 0, (context, _) =>
      Value.List([.. (context.Arguments ?? []).Select(Value.String)])),

    // A line without its line break, or none at the end of the input. What
    // was written goes out first, so a prompt shows before the program waits.
    Native("read_line", 0, (context, _) =>
    {
      context.Output.Flush();
      return context.Input?.ReadLine() is { } line ? Value.String(line) : Value.None;
    }),

    // Stops the program with a runtime error, for errors raised from Fors.
    Native("fail", 1, (_, arguments) => throw new RuntimeError(arguments[0].AsString)),

    // An item the standard library knows is there: unlike get, it gives the
    // item itself rather than an optional, which is ambiguous when the items
    // are optional themselves.
    Native("item", 2, (_, arguments) =>
    {
      var list = arguments[0].AsList;
      var index = arguments[1].AsInt;
      return index >= 0 && index < list.Length
        ? list[(int)index]
        : throw new RuntimeError($"index {index} is out of range for a list of {list.Length} items");
    }),

    // sort's order, for the standard library's functions that order by a key.
    Native("compare", 2, (_, arguments) => Value.Int(Math.Sign(Lists.Compare(arguments[0], arguments[1])))),
  ];

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation) =>
    new(name, arity, implementation, Module);
}
