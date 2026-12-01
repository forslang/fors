using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Fors.Tests;

// std.net: listening, accepting, connecting, reading and writing, on the VM
// and natively (with the leak check on).
public class NetTests : IDisposable
{
  private readonly string _folder = Directory.CreateTempSubdirectory("fors-net-").FullName;

  public void Dispose()
  {
    Directory.Delete(_folder, recursive: true);
    GC.SuppressFinalize(this);
  }

  private static string Program(string body) => $$"""
    use std.net
    use std.tasks
    use std.time.durations

    {{body}}
    """;

  // The program's output on the VM, or natively through the CLI (falling
  // back to the VM where clang isn't).
  private string Run(string body, bool vm)
  {
    var source = Program(body);
    if (vm)
    {
      var output = new StringWriter { NewLine = "\n" };
      Assert.Empty(Pipeline.Run(source, output));
      return output.ToString();
    }

    var path = Path.Combine(_folder, "net.fors");
    File.WriteAllText(path, source);
    var start = new ProcessStartInfo("dotnet")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardOutputEncoding = Encoding.UTF8,
      Environment = { ["FORS_CHECK_LEAKS"] = "1" },
    };
    foreach (var argument in (string[])[typeof(Fors.Cli.Commands.ForsCommand).Assembly.Location, "run", path])
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    var errors = process.StandardError.ReadToEndAsync();
    var result = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    Assert.True(process.ExitCode == 0, errors.Result);
    return result.Replace("\r\n", "\n");
  }

  // A server task and a client in one program: lines with either line
  // break, a delimiter, exact bytes, and everything until the other side
  // closes.
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void AServerAndAClient_TalkBothWays(bool vm)
  {
    var body = """
      net.listen("127.0.0.1", 0) ?? exit(1) -> listener
      tasks.scope(fn(scope) {
        scope >> tasks.spawn(fn() {
          listener >> net.accept ?? exit(2) -> server
          server >> net.read_line(100) ?? exit(3) -> first
          server >> net.read_line(100) ?? exit(3) -> second
          server >> net.read_until(";", 100) ?? exit(3) -> part
          server >> net.read_exact(3) ?? exit(3) -> three
          "{first ?? "-"}|{second ?? "-"}|{part ?? "-"}|{three ?? bytes("")}\n" >> net.write_text(server) ?? exit(4) -> _sent
          server >> net.close
        }) -> _task
        net.connect("127.0.0.1", listener >> net.port) ?? exit(5) -> client
        "one\r\ntwo\nthree;abc" >> net.write_text(client) ?? exit(6) -> _sent
        client >> net.read_all ?? exit(7) -> answer
        answer >> std.binary.to_text >> print
        client >> net.read_line(100) >> print
        client >> net.close
      }) -> _scope
      """;

    Assert.Equal("Ok(\"one|two|three;|bytes([97, 98, 99])\\n\")\nOk(none)\n", Run(body, vm));
  }

  // One task writes to a connection while another waits to read from it:
  // the write goes out at once rather than after the read, which a
  // subscriber pushed messages while it waits for commands needs.
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void AConnection_IsWrittenWhileAnotherTaskReadsIt(bool vm)
  {
    var body = """
      net.listen("127.0.0.1", 0) ?? exit(1) -> listener
      tasks.scope(fn(scope) {
        scope >> tasks.spawn(fn() {
          listener >> net.accept ?? exit(2) -> server
          tasks.scope(fn(inner) {
            inner >> tasks.spawn(fn() { server >> net.read_line(100) }) -> reading
            "pushed\n" >> net.write_text(server) ?? exit(3) -> _sent
            reading >> tasks.wait >> print
          }) -> _inner
          server >> net.close
        }) -> _task
        net.connect("127.0.0.1", listener >> net.port) ?? exit(4) -> client
        client >> net.read_line(100) >> print
        "done\n" >> net.write_text(client) ?? exit(5) -> _sent
        client >> net.read_line(100) >> print
        client >> net.close
      }) -> _scope
      """;

    Assert.Equal("Ok(\"pushed\")\nOk(\"done\")\nOk(none)\n", Run(body, vm));
  }

  // A read waits no longer than the timeout set; with none it waits as
  // long as it takes.
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void AReadPastItsTimeout_TimesOut(bool vm)
  {
    var body = """
      net.listen("127.0.0.1", 0) ?? exit(1) -> listener
      net.connect("127.0.0.1", listener >> net.port) ?? exit(2) -> client
      listener >> net.accept ?? exit(3) -> server
      server >> net.set_timeout(durations.milliseconds(50))
      server >> net.read_line(100) >> match {
        Err(net.TimedOut) { "timed out" }
        other { "{other}" }
      } >> print
      client >> net.close
      server >> net.close
      """;

    Assert.Equal("timed out\n", Run(body, vm));
  }

  // Pending: nothing yet, then bytes that have arrived (read or not), then
  // nothing once they're read, then the other side closing it.
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void Pending_SaysWhetherAReadWouldWait(bool vm)
  {
    var body = """
      fn settle() { durations.milliseconds(50) >> durations.sleep }
      net.listen("127.0.0.1", 0) ?? exit(1) -> listener
      net.connect("127.0.0.1", listener >> net.port) ?? exit(2) -> client
      listener >> net.accept ?? exit(3) -> server
      server >> net.pending >> print
      "one\ntwo\n" >> net.write_text(client) ?? exit(4) -> _sent
      settle()
      server >> net.pending >> print
      server >> net.read_line(100) ?? exit(5) -> _first
      server >> net.pending >> print
      server >> net.read_line(100) ?? exit(5) -> _second
      server >> net.pending >> print
      client >> net.close
      settle()
      server >> net.pending >> print
      server >> net.close
      """;

    Assert.Equal("false\ntrue\ntrue\nfalse\ntrue\n", Run(body, vm));
  }

  // Connecting where nothing listens, and listening where something does,
  // are errors of their own kinds.
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void ConnectingAndListening_FailAsTheirKinds(bool vm)
  {
    var taken = new TcpListener(IPAddress.Loopback, 0);
    taken.Start();
    var unused = new TcpListener(IPAddress.Loopback, 0);
    unused.Start();
    var refusing = ((IPEndPoint)unused.LocalEndpoint).Port;
    unused.Stop();
    try
    {
      var body = $$"""
        net.connect("127.0.0.1", {{refusing}}) >> match {
          Ok(_) { "connected" }
          Err(net.Refused) { "refused" }
          Err(error) { error >> net.describe }
        } >> print
        net.listen("127.0.0.1", {{((IPEndPoint)taken.LocalEndpoint).Port}}) >> match {
          Ok(_) { "listening" }
          Err(net.InUse) { "in use" }
          Err(error) { error >> net.describe }
        } >> print
        net.connect("no-such-host.invalid", 80) >> match {
          Err(net.NotFound) { "not found" }
          other { "{other}" }
        } >> print
        """;

      Assert.Equal("refused\nin use\nnot found\n", Run(body, vm));
    }
    finally
    {
      taken.Stop();
    }
  }
}
