using System.Runtime.CompilerServices;

namespace Fors.Tests;

// Pipeline.Format: line breaks stay where they are written; indentation,
// spaces between tokens, blank lines and trailing whitespace get Fors's
// one layout, and only whitespace ever changes.
public class FormatterTests
{
  private static string Format(string source)
  {
    var result = Pipeline.Format(source);
    Assert.Empty(result.Diagnostics);
    return result.Text;
  }

  [Theory]
  [InlineData("1+2*3>>print", "1 + 2 * 3 >> print\n")]
  [InlineData("x  ->  y", "x -> y\n")]
  [InlineData("f( 1 , 2 )", "f(1, 2)\n")]
  [InlineData("[ 1,2 ,3 ]", "[1, 2, 3]\n")]
  [InlineData("[ \"a\" : 1 ]", "[\"a\": 1]\n")]
  [InlineData("[ : ]", "[:]\n")]
  [InlineData("-x + - 1 - -2", "-x + -1 - -2\n")]
  [InlineData("! ( a && b )", "!(a && b)\n")]
  [InlineData("1 .. 5", "1..5\n")]
  [InlineData("1 ..= n >> for i {i}", "1..=n >> for i { i }\n")]
  [InlineData("p . x", "p.x\n")]
  [InlineData("x  ?  -> y", "x? -> y\n")]
  [InlineData("f(x) ?", "f(x)?\n")]
  [InlineData("x ?>>f ?? 0", "x ?>> f ?? 0\n")]
  [InlineData("fn f( a : int , b:[ int ] ) : int ? {a}", "fn f(a: int, b: [int]): int? { a }\n")]
  [InlineData("fn map [T] (xs:[T]):[T] {xs}", "fn map[T](xs: [T]): [T] { xs }\n")]
  [InlineData("fn (x) {x*2} -> f", "fn(x) { x * 2 } -> f\n")]
  [InlineData("struct P{x:int,y:int=0}", "struct P { x: int, y: int = 0 }\n")]
  [InlineData("P(x:1) with (x:2) -> p", "P(x: 1) with(x: 2) -> p\n")]
  [InlineData("if x {1} else {2}", "if x { 1 } else { 2 }\n")]
  [InlineData("if x { }", "if x {}\n")]
  [InlineData("use std.strings.{ split -> s,trim }", "use std.strings.{split -> s, trim}\n")]
  [InlineData("\"a {x+1} b { f( y ) }\"", "\"a {x + 1} b {f(y)}\"\n")]
  [InlineData("\"tab\\t \\\"q\\\" \\{\"", "\"tab\\t \\\"q\\\" \\{\"\n")]
  [InlineData("return -1", "return -1\n")]
  [InlineData("x >> match { Circle(r) {r} _ {0} }", "x >> match { Circle(r) { r } _ { 0 } }\n")]
  [InlineData("[1]>>lists.map(_)", "[1] >> lists.map(_)\n")]
  [InlineData("( 1,\"a\" ) -> mut( a , b )", "(1, \"a\") -> mut (a, b)\n")]
  [InlineData("p . 0 + p.1", "p.0 + p.1\n")]
  [InlineData("xs>>( min,max )->( lo,hi )", "xs >> (min, max) -> (lo, hi)\n")]
  [InlineData("m>>for( k,v ){ v }", "m >> for (k, v) { v }\n")]
  [InlineData("fn f(p:( int,string )):(int,int)?{ none }", "fn f(p: (int, string)): (int, int)? { none }\n")]
  public void SpacesWithinALine_FollowOneLayout(string source, string formatted)
  {
    Assert.Equal(formatted, Format(source));
  }

  [Theory]
  [InlineData("use std.strings\nuse std.lists\nuse common", "use common\nuse std.lists\nuse std.strings\n")]
  [InlineData("use lexer.{Token, show}", "use lexer.{show, Token}\n")]
  [InlineData("use std.strings.{split -> s, chars, lines,}", "use std.strings.{chars, lines, split -> s,}\n")]
  [InlineData("use b.Zed\nuse b.apple", "use b.apple\nuse b.Zed\n")]
  public void UseLines_AndTheNamesInTheirLists_AreSorted(string source, string formatted)
  {
    Assert.Equal(formatted, Format(source));
  }

  [Fact]
  public void UseGroups_StaySeparate_AndTakeTheirCommentsAlong()
  {
    const string source = """
                          use std.strings  # text
                          use std.lists

                          use utils
                          use common
                          # mine
                          use b
                          use a
                          """;

    const string formatted = """
                             use std.lists
                             use std.strings  # text

                             use common
                             use utils
                             # mine
                             use a
                             use b

                             """;

    Assert.Equal(formatted.ReplaceLineEndings("\n"), Format(source));
  }

  [Fact]
  public void AUseOverSeveralLines_StaysWhereItIs()
  {
    const string source = "use z\nuse std.strings.{\n  trim,\n  chars\n}\nuse a";

    Assert.Equal("use z\nuse std.strings.{\n  trim,\n  chars\n}\nuse a\n", Format(source));
  }

  [Fact]
  public void Indentation_FollowsTheBrackets()
  {
    const string source = """
                          fn f(n: int): int {
                          if n > 0 {
                                n
                          } else {
                           0
                          }
                          }
                          """;

    Assert.Equal("fn f(n: int): int {\n  if n > 0 {\n    n\n  } else {\n    0\n  }\n}\n", Format(source));
  }

  [Fact]
  public void ALineContinuingAFlow_IsIndentedOneMore()
  {
    const string source = """
                          "a b"
                          >> strings.words
                              >> for w {
                          w
                          }
                          -> words
                          """;

    Assert.Equal("\"a b\"\n  >> strings.words\n  >> for w {\n    w\n  }\n  -> words\n", Format(source));
  }

  [Fact]
  public void BracketsOpenedOnOneLine_IndentTheirInsideOnce()
  {
    const string source = "f([\n1,\n2,\n])\nlists.map(xs, fn(x) {\nx\n})";

    Assert.Equal("f([\n  1,\n  2,\n])\nlists.map(xs, fn(x) {\n  x\n})\n", Format(source));
  }

  [Fact]
  public void ElseOnItsOwnLine_StaysWithItsIf()
  {
    const string source = "if a { 1 }\n  else b { 2 }\n      else { 3 }";

    Assert.Equal("if a { 1 }\nelse b { 2 }\nelse { 3 }\n", Format(source));
  }

  [Fact]
  public void BlankLines_AreAtMostOne_AndNeverAtTheEdges()
  {
    const string source = "\n\n1 -> a\n\n\n\n2 -> b\nfn f() {\n\n  a >> print\n\n}\n\n\n";

    Assert.Equal("1 -> a\n\n2 -> b\nfn f() {\n  a >> print\n}\n", Format(source));
  }

  [Fact]
  public void TrailingWhitespace_IsRemoved_AndTheFileEndsWithALineBreak()
  {
    Assert.Equal("1 -> a\n# note\n", Format("1 -> a   \n# note   "));
  }

  [Fact]
  public void CommentsOnTheirOwnLine_AreIndentedAsTheCodeAfterThem()
  {
    const string source = """
                          # Doubles.
                            fn double(n: int): int {
                                    # the answer
                          n * 2
                                # at the end
                          }
                          """;

    Assert.Equal(
      "# Doubles.\nfn double(n: int): int {\n  # the answer\n  n * 2\n  # at the end\n}\n",
      Format(source));
  }

  [Fact]
  public void TrailingComments_OnNeighbouringLines_AreAligned()
  {
    const string source = """
                          [
                            "7", # seven
                            # a group
                            "123+4",  # sum

                            "1", # one
                          ] >> print # done
                          2 -> two # alone
                          """;

    const string formatted = """
                             [
                               "7",      # seven
                               # a group
                               "123+4",  # sum

                               "1",      # one
                             ] >> print  # done
                             2 -> two    # alone

                             """;

    Assert.Equal(formatted.ReplaceLineEndings("\n"), Format(source));
  }

  [Fact]
  public void WindowsLineEndings_AreKept()
  {
    Assert.Equal("1 -> a\r\nfn f() {\r\n  a\r\n}\r\n", Format("1->a\r\nfn f() {\r\na\r\n}"));
  }

  [Fact]
  public void AFileWithErrors_IsLeftAlone_WithItsErrors()
  {
    const string source = "1 +   )\n";

    var result = Pipeline.Format(source);

    Assert.False(result.Formatted);
    Assert.NotEmpty(result.Diagnostics);
    Assert.Equal(source, result.Text);
  }

  [Fact]
  public void AFileWithOnlyTypeErrors_IsStillFormatted()
  {
    Assert.Equal("1 + \"a\" -> x\n", Format("1+\"a\"->x"));
  }

  [Fact]
  public void AnEmptyFile_StaysEmpty()
  {
    Assert.Equal("", Format(""));
    Assert.Equal("", Format("\n\n  \n"));
  }

  // Every example and standard library file: formatting changes no token,
  // and formatting again changes nothing.
  public static TheoryData<string> Files()
  {
    var root = RepositoryRoot();
    var data = new TheoryData<string>();
    foreach (var folder in new[] { "examples", Path.Combine("src", "Fors", "Std") })
    {
      foreach (var file in Directory.EnumerateFiles(Path.Combine(root, folder), "*.fors", SearchOption.AllDirectories)
                 .Where(f => Path.GetFileName(f) != "scratch.fors")
                 .Order(StringComparer.Ordinal))
      {
        data.Add(Path.GetRelativePath(root, file));
      }
    }

    return data;
  }

  [Theory]
  [MemberData(nameof(Files))]
  public void FormattingARealFile_IsStable(string file)
  {
    var once = Format(File.ReadAllText(Path.Combine(RepositoryRoot(), file)));

    Assert.Equal(once, Format(once));
  }

  private static string RepositoryRoot([CallerFilePath] string thisFile = "") =>
    Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));
  [Fact]
  public void ALineAfterABinaryOperator_ContinuesTheExpression()
  {
    Assert.Equal("""
      fn f(a: bool, b: bool, c: bool): int {
        if a ||
          b ||
          c {
          1
        } else {
          2
        }
      }
      1 +
        2 >> print

      """.ReplaceLineEndings("\n"),
      Format("fn f(a: bool, b: bool, c: bool): int {\nif a ||\nb ||\nc {\n1\n} else {\n2\n}\n}\n1 +\n2 >> print\n"));
  }

  [Fact]
  public void ABlockAfterABracketClosedOnALaterLine_CountsFromWhereItOpened()
  {
    Assert.Equal("""
      x >> match {
        (A(a),
          B(b)) {
          a
        }
        _ { 0 }
      }

      """.ReplaceLineEndings("\n"),
      Format("x >> match {\n(A(a),\nB(b)) {\na\n}\n_ { 0 }\n}\n"));
  }

  [Fact]
  public void AContinuedLine_InsideABlock_KeepsTheBlocksIndentation()
  {
    Assert.Equal("""
      [1, 2] >> for x {
        x *
          2
      } -> ys
      x >> match {
        true |
          false { 1 }
      }

      """.ReplaceLineEndings("\n"),
      Format("[1, 2] >> for x {\nx *\n2\n} -> ys\nx >> match {\ntrue |\nfalse { 1 }\n}\n"));
  }
}
