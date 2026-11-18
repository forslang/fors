using Fors.Bytecode;
using Fors.Compiling;
using Fors.Runtime;
using Fors.Syntax;

namespace Fors.Tests;

// A call that is the last thing a function does reuses its frame
// (TailCall), so recursion in tail position runs in constant stack: through
// blocks, an if's branches, a match's arms, a then's body and a return's
// value. In a function returning none, only a call to itself is one, since
// its value is dropped.
public class TailCallTests
{
  private static (string Output, IReadOnlyList<Diagnostic> Diagnostics) RunWithDiagnostics(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output);
    return (output.ToString(), diagnostics);
  }

  private static string Run(string source)
  {
    var (output, diagnostics) = RunWithDiagnostics(source);
    Assert.Empty(diagnostics);
    return output;
  }

  // Far past the 21,000 or so calls a frame each allows.
  [Theory]
  [InlineData("fn count(n: int, acc: int): int { if n == 0 { acc } else { count(n - 1, acc + 1) } }\ncount(1000000, 0) >> print", "1000000")]
  [InlineData("fn down(n: int) { if n > 0 { down(n - 1) } }\ndown(500000)\n\"done\" >> print", "done")]
  [InlineData("fn f(n: int): int {\n  if n == 0 { return 7 }\n  return f(n - 1)\n}\nf(300000) >> print", "7")]
  [InlineData("fn f(n: int): int { n >> match { 0 { 1 } _ { f(n - 1) } } }\nf(300000) >> print", "1")]
  [InlineData("fn f(n: int): int { n >> then k { if k == 0 { 2 } else { f(k - 1) } } }\nf(300000) >> print", "2")]
  [InlineData("fn f(n: int): int { { 1 -> one\n  if n == 0 { one } else { f(n - one) } } }\nf(300000) >> print", "1")]
  [InlineData("fn is_even(n: int): bool { if n == 0 { true } else { is_odd(n - 1) } }\nfn is_odd(n: int): bool { if n == 0 { false } else { is_even(n - 1) } }\nis_even(300001) >> print", "false")]
  [InlineData("fn outer(n: int): int {\n  fn loop(k: int, acc: int): int { if k == 0 { acc } else { loop(k - 1, acc + n) } }\n  loop(200000, 0)\n}\nouter(3) >> print", "600000")]
  public void RecursionInTailPosition_RunsInConstantStack(string code, string expected)
  {
    Assert.Equal($"{expected}\n", Run(code));
  }

  // A lambda inside a function, and a generic function passing on the
  // dictionary of its trait.
  [Fact]
  public void TailCalls_CarryCapturesAndDictionaries()
  {
    const string code = """
      trait Show { fn show(v: Self): string }
      impl Show for int { fn show(n: int): string { "#{n}" } }
      fn last_shown[T: Show](xs: [T], i: int): string {
        if i == (xs >> length) - 1 { xs >> get(i) >> expect("there") >> show } else { last_shown(xs, i + 1) }
      }
      0..100000 >> for i { i } -> xs
      last_shown(xs, 0) >> print
      """;

    Assert.Equal("#99999\n", Run(code));
  }

  // The value comes back as it would from an ordinary call, natives too.
  [Theory]
  [InlineData("fn f(x: int): string { x >> string }\n5 >> f >> print", "5")]
  [InlineData("fn f(xs: [int]): [int] { xs >> push(1) }\n[] >> f >> print", "[1]")]
  // in a function returning none, another function's value is dropped
  [InlineData("fn f(xs: [int]) { xs >> push(1) }\n[] >> f >> print", "none")]
  public void ATailCall_GivesTheCalleesValue(string code, string expected)
  {
    Assert.Equal($"{expected}\n", Run(code));
  }

  // A call with work left after it is an ordinary one, and endless
  // recursion of that kind still ends in a stack overflow.
  [Fact]
  public void RecursionWithWorkLeft_StillOverflows()
  {
    var (_, diagnostics) = RunWithDiagnostics("fn f(n: int): int { 1 + f(n + 1) }\nf(0) >> print");

    Assert.Equal("stack overflow", Assert.Single(diagnostics).Message);
  }

  [Theory]
  [InlineData("fn f(n: int): int { f(n) }", "TailCall")]
  [InlineData("fn f(n: int): int { 1 + f(n) }", "Call")]
  [InlineData("fn f(n: int): int { if n > 0 { f(n - 1) } else { 0 } }", "TailCall")]
  [InlineData("fn f(n: int): int { f(n) -> x\n  x }", "Call")]
  [InlineData("fn g(n: int) {}\nfn f(n: int) { g(n) }", "Call")]
  [InlineData("fn f(n: int) { f(n) }", "TailCall")]
  [InlineData("fn f(xs: [int]): [int] { xs >> std.lists.map(fn(x) { x }) }", "TailCall")]
  [InlineData("fn f(xs: [int]): [[int]] { xs >> for x { [x] >> push(x) } }", "Call")]
  public void OnlyTheLastCall_IsATailCall(string code, string expected)
  {
    var diagnostics = new DiagnosticBag();
    var chunk = new Compiler(Pipeline.Parse(code).Program, diagnostics).Compile();
    var f = chunk.Constants.Single(c => c.IsFunction && c.AsFunction.Name == "f").AsFunction;

    Assert.Contains(f.Chunk.Instructions,
      i => i.Op == (expected == "TailCall" ? OpCode.TailCall : OpCode.Call));
    if (expected == "Call")
    {
      Assert.DoesNotContain(f.Chunk.Instructions, i => i.Op == OpCode.TailCall);
    }
  }

  [Fact]
  public void AnErrorInATailCalledFunction_PointsAtItsPlace()
  {
    const string code = "fn g(n: int): int { 10 / n }\nfn f(n: int): int { g(n) }\nf(0) >> print";
    var (_, diagnostics) = RunWithDiagnostics(code);

    var error = Assert.Single(diagnostics);
    Assert.Equal(("division by zero", "10 / n"), (error.Message, code[error.Span.Start.Index..error.Span.End.Index]));
  }

  // The standard library's code hides its spans, so an error there is
  // reported at the nearest call from the program; a tail call into it
  // keeps the program's frame, so that is the call in tail position, not
  // the call of the function holding it.
  [Fact]
  public void AnErrorInTheLibraryCalledInTailPosition_PointsAtThatCall()
  {
    const string code = "fn f(xs: [int]): [[int]] {\n  xs >> std.lists.chunks(0)\n}\nf([1]) >> print";
    var (_, diagnostics) = RunWithDiagnostics(code);

    var error = Assert.Single(diagnostics);
    Assert.Equal((2, 3), (error.Span.Start.Line, error.Span.Start.Column));
  }

  [Fact]
  public void TailCalls_SurviveABuiltFile()
  {
    var built = Pipeline.Build(
      "fn count(n: int, acc: int): int { if n == 0 { acc } else { count(n - 1, acc + 1) } }\ncount(500000, 0) >> print",
      "prog.fors");
    Assert.Empty(built.Diagnostics);
    var output = new StringWriter { NewLine = "\n" };

    var result = Pipeline.RunBytecode(built.Bytes, output);

    Assert.Empty(result.Diagnostics);
    Assert.Equal("500000\n", output.ToString());
  }

  [Fact]
  public void ATailCall_IsListedWithItsArguments()
  {
    Assert.Contains("TailCall", Pipeline.Compile("fn f(n: int): int { f(n) }").Disassembly);
    Assert.Contains("args 1", Pipeline.Compile("fn f(n: int): int { f(n) }").Disassembly);
  }
}
