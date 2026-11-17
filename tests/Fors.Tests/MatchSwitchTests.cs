using Fors.Bytecode;
using Fors.Runtime;

namespace Fors.Tests;

// A match whose first arms (three or more) each test only a literal or a
// case starts with a MatchSwitch, which jumps straight to the arm that fits;
// a value none of them fits goes on to the remaining arms, tested in turn.
public class MatchSwitchTests
{
  private const string Shapes = "enum Shape { Circle(int), Rect(int, int), Empty }\n";

  private static readonly Span Nowhere = new(new Position(0, 1, 1), new Position(1, 1, 2));

  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run(source, output));
    return output.ToString();
  }

  private static string Disassembly(string source)
  {
    var compiled = Pipeline.Compile(source);
    Assert.Empty(compiled.Diagnostics);
    return compiled.Disassembly;
  }

  private static string RunBuilt(string source)
  {
    var built = Pipeline.Build(source, "match.fors");
    Assert.Empty(built.Diagnostics);
    var output = new StringWriter { NewLine = "\n" };
    var result = Pipeline.RunBytecode(built.Bytes, output);
    Assert.Null(result.FileError);
    Assert.Empty(result.Diagnostics);
    return output.ToString();
  }

  // A match ending a function's body returns from each arm, but the jumps in
  // its table are data and stay jumps.
  [Fact]
  public void AMatchEndingAFunction_KeepsItsTableOfJumps()
  {
    const string source = """
      fn size(word: string): int {
        word >> match {
          "one" { 1 }
          "two" { 2 }
          "three" { 3 }
          _ { 0 }
        }
      }
      ["two", "three", "one", "four"] >> for w { w >> size } >> print
      """;

    var lines = Disassembly(source).Split('\n');
    var table = Array.FindIndex(lines, l => l.Contains("MatchSwitch     arms 3"));

    Assert.True(table >= 0);
    for (var i = 1; i <= 6; i++)
    {
      Assert.Contains(i % 2 == 1 ? "Constant" : "Jump", lines[table + i]);
    }

    Assert.Equal("[2, 3, 1, 0]\n", Run(source));
    Assert.Equal("[2, 3, 1, 0]\n", RunBuilt(source));
  }

  private const string Words = """
    fn kind(word: string): string {
      word >> match {
        "a" { "first" }
        "b" { "second" }
        "c" { "third" }
        _ { "other" }
      }
    }
    ["a", "b", "c", "d", ""] >> for w { w >> kind } >> print
    """;

  [Fact]
  public void ThreeLiteralArms_StartWithAMatchSwitch()
  {
    var disassembly = Disassembly(Words);

    Assert.Contains("MatchSwitch     arms 3", disassembly);
  }

  [Fact]
  public void LiteralArms_RunTheArmThatFits_AndTheRestForOtherValues()
  {
    Assert.Equal("[\"first\", \"second\", \"third\", \"other\", \"other\"]\n", Run(Words));
  }

  [Theory]
  [InlineData("""x >> match { "a" { 1 } "b" { 2 } _ { 0 } }""")]
  [InlineData("""x >> match { other { 1 } }""")]
  [InlineData("""x >> match { _ { 0 } "a" { 1 } "b" { 2 } "c" { 3 } }""")]
  public void FewerThanThreeLeadingKeyArms_AreTestedInTurn(string match)
  {
    var disassembly = Disassembly("\"a\" -> x\n" + match + " >> print");

    Assert.DoesNotContain("MatchSwitch", disassembly);
  }

  [Fact]
  public void CaseArms_BindTheirValues()
  {
    const string source = Shapes + """
      fn area(s: Shape): int {
        s >> match {
          Circle(r) { 3 * r * r }
          Rect(w, h) { w * h }
          Empty { 0 }
        }
      }
      [Circle(2), Rect(3, 4), Empty] >> for s { s >> area } >> print
      """;

    Assert.Contains("MatchSwitch     arms 3", Disassembly(source));
    Assert.Equal("[12, 12, 0]\n", Run(source));
  }

  [Fact]
  public void ACaseArmTestingItsValue_EndsTheTable_AndIsTestedInTurn()
  {
    const string source = Shapes + """
      fn name(s: Shape): string {
        s >> match {
          Rect(_, _) { "rect" }
          Empty { "empty" }
          Circle(_) { "circle" }
          Circle(1) { "unit" }
        }
      }
      [Circle(1), Circle(2), Rect(1, 1), Empty] >> for s { s >> name } >> print
      """;

    Assert.Equal("[\"circle\", \"circle\", \"rect\", \"empty\"]\n", Run(source));
  }

  [Fact]
  public void ArmsAfterTheTable_StillTestTheirPatterns()
  {
    const string working = Shapes + """
      fn name(s: Shape): string {
        s >> match {
          Empty { "empty" }
          Rect(1, 1) { "square" }
          Rect(_, _) { "rect" }
          Circle(1) { "unit" }
          Circle(r) { "circle {r}" }
        }
      }
      [Empty, Rect(1, 1), Rect(2, 1), Circle(1), Circle(5)] >> for s { s >> name } >> print
      """;

    Assert.Equal("[\"empty\", \"square\", \"rect\", \"unit\", \"circle 5\"]\n", Run(working));
  }

  [Fact]
  public void AnOptionalValue_FindsTheNoneArm()
  {
    const string source = """
      ["+", "-", "x"] -> signs
      0..4 >> for i {
        signs >> get(i) >> match {
          none { "end" }
          "+" { "plus" }
          "-" { "minus" }
          other { other }
        }
      } >> print
      """;

    Assert.Contains("MatchSwitch     arms 3", Disassembly(source));
    Assert.Equal("[\"plus\", \"minus\", \"x\", \"end\"]\n", Run(source));
  }

  [Fact]
  public void IntArms_AreKeys()
  {
    const string source = """
      0..5 >> for n { n >> match { 1 { "one" } 2 { "two" } 3 { "three" } _ { "many" } } } >> print
      """;

    Assert.Contains("MatchSwitch     arms 3", Disassembly(source));
    Assert.Equal("[\"many\", \"one\", \"two\", \"three\", \"many\"]\n", Run(source));
  }

  [Fact]
  public void TheFirstArmWithAKey_Wins()
  {
    const string source = """
      "a" >> match { "a" { 1 } "b" { 2 } "a" { 3 } _ { 0 } } >> print
      """;

    Assert.Equal("1\n", Run(source));
  }

  [Fact]
  public void AMatchRunManyTimes_InFunctionsAndLoops_GivesTheSameAnswers()
  {
    const string source = Shapes + """
      fn score(s: Shape): int { s >> match { Circle(r) { r } Rect(w, h) { w + h } Empty { 0 } } }
      0 -> mut total
      0..3000 >> for i {
        if i % 3 == 0 { Circle(i) } else i % 3 == 1 { Rect(i, 1) } else { Empty } -> s
        total + (s >> score) => total
      }
      total >> print
      """;

    Assert.Equal("2999000\n", Run(source));
  }

  [Fact]
  public void ABuiltFile_FindsCasesReadBackAsCopies()
  {
    const string source = Shapes + """
      [Circle(2), Rect(3, 4), Empty] >> for s {
        s >> match { Circle(r) { r } Rect(w, h) { w * h } Empty { 0 } }
      } >> print
      ["b", "z"] >> for w { w >> match { "a" { 1 } "b" { 2 } "c" { 3 } _ { 0 } } } >> print
      """;

    Assert.Equal(Run(source), RunBuilt(source));
    Assert.Equal("[2, 12, 0]\n[2, 0]\n", RunBuilt(source));
  }

  // Hand-built chunks: a MatchSwitch whose pairs aren't there, or aren't a
  // Constant and a Jump, makes the file damaged rather than the VM crash.
  private static Chunk Switch(int pairs, params OpCode[] after)
  {
    var chunk = new Chunk { GlobalCount = Builtins.Functions.Count };
    chunk.AddConstant(Value.String("a"));
    chunk.Add(OpCode.Constant, Nowhere, 0);
    chunk.Add(OpCode.MatchSwitch, Nowhere, pairs);
    foreach (var op in after)
    {
      chunk.Add(op, Nowhere, 0);
    }

    chunk.Add(OpCode.Pop, Nowhere);
    return chunk;
  }

  private static string? ReadError(Chunk chunk)
  {
    ChunkReader.TryRead(ChunkWriter.Write(chunk, "match.fors"), out _, out _, out var error);
    return error;
  }

  [Fact]
  public void AWellFormedSwitch_IsAccepted()
  {
    Assert.Null(ReadError(Switch(1, OpCode.Constant, OpCode.Jump)));
  }

  [Theory]
  [InlineData(-1)]
  [InlineData(2)]
  [InlineData(1000)]
  public void PairsPastTheEnd_AreDamaged(int pairs)
  {
    Assert.Equal("the file is damaged", ReadError(Switch(pairs, OpCode.Constant, OpCode.Jump)));
  }

  [Theory]
  [InlineData("Jump", "Constant")]
  [InlineData("Constant", "Pop")]
  [InlineData("MatchSwitch", "Jump")]
  public void PairsOfOtherInstructions_AreDamaged(string first, string second)
  {
    var chunk = Switch(1, Enum.Parse<OpCode>(first), Enum.Parse<OpCode>(second));

    Assert.Equal("the file is damaged", ReadError(chunk));
  }
}
