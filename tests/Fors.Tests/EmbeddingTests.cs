using Fors.Syntax;

namespace Fors.Tests;

// `..Other` in a struct copies in Other's fields (`without(…)` leaving some
// out), and `..value` among a creation's arguments fills fields from
// another struct value: a field the target lacks must be left out, one two
// spreads have must be named, and a named field wins.
public sealed class EmbeddingTests : IDisposable
{
  private readonly string _folder = Directory.CreateTempSubdirectory("fors-embed-").FullName;

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  private string Run(string source, string? path = null)
  {
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output, path: path);
    Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.Span.Start.Line}:{e.Span.Start.Column} {e.MessageWithHint}")));
    return output.ToString();
  }

  private static IReadOnlyList<Diagnostic> Errors(string source, string? path = null) =>
    Pipeline.Compile(source, path: path).Diagnostics;

  private static IReadOnlyList<string> Messages(string source) => [.. Errors(source).Select(e => e.Message)];

  private const string Shapes = """
    struct Article { id: string, title: string, body: string = "", author_id: string? = none }
    struct Author { id: string, name: string }

    """;

  [Fact]
  public void TheParser_KeepsEmbedsAndSpreads()
  {
    var parsed = Pipeline.Parse("struct V { x: int, ..A without(b, c), y: int }\nV(..a without(b), y: 1)");

    Assert.Empty(parsed.Diagnostics);
    Assert.Equal("(struct V ((x int) (.. A (without b c)) (y int)))", Printer.Print(parsed.Program.Structs[0]));
    Assert.Equal("(call V (.. a (without b)) (y: 1))", Printer.Print(parsed.Program.Statements[0]));
  }

  [Fact]
  public void AnEmbed_CopiesTheFieldsInWhereItStands()
  {
    Assert.Equal("""
      V(first: 0, id: "a", title: "t", body: "", author_id: none, last: true)
      t

      """, Run(Shapes + """
      struct V { first: int, ..Article, last: bool }
      V(first: 0, id: "a", title: "t", last: true) -> v
      v >> print
      v.title >> print
      """));
  }

  [Fact]
  public void Without_LeavesFieldsOut()
  {
    Assert.Equal("Summary(id: \"a\", title: \"t\")\n", Run(Shapes + """
      struct Summary { ..Article without(body, author_id) }
      Summary(id: "a", title: "t") >> print
      """));
  }

  [Fact]
  public void TheJsonDerive_SeesFlatFields()
  {
    Assert.Equal("{\"author\":{\"id\":\"u\",\"name\":\"S\"},\"author_id\":\"u\",\"body\":\"\",\"id\":\"a\",\"title\":\"t\"}\n", Run("""
      use std.json
      struct Article: json.Jsonable { id: string, title: string, body: string = "", author_id: string? = none }
      struct Author: json.Jsonable { id: string, name: string }
      struct ArticleView: json.Jsonable { ..Article, author: Author? = none }
      Article(id: "a", title: "t", author_id: "u") -> article
      ArticleView(..article, author: Author(id: "u", name: "S")) >> json.encode >> print
      """));
  }

  [Fact]
  public void AGenericStruct_IsEmbeddedWithItsArguments()
  {
    Assert.Equal("W(value: 1, label: \"one\")\nG(value: \"x\", extra: 2)\n", Run("""
      struct Box[T] { value: T }
      struct W { ..Box[int], label: string }
      struct G[T] { ..Box[T], extra: int }
      W(value: 1, label: "one") >> print
      G(value: "x", extra: 2) >> print
      """));
  }

  [Fact]
  public void AnEmbedOfAnEmbed_GetsEveryField()
  {
    Assert.Equal("C(a: 1, b: 2, c: 3)\n", Run("""
      struct C { ..B, c: int }
      struct B { ..A, b: int }
      struct A { a: int }
      C(a: 1, b: 2, c: 3) >> print
      """));
  }

  [Theory]
  [InlineData("struct V { ..Article, title: int }", "V declares 'title' itself, and Article has one too")]
  [InlineData("struct V { ..Article, ..Author }", "'id' comes from both Article and Author")]
  [InlineData("struct V { ..V }", "'V' copies in its own fields")]
  [InlineData("struct V { ..Nope }", "unknown struct 'Nope'")]
  [InlineData("struct V { ..Article without(nope) }", "Article has no field 'nope' to leave out")]
  [InlineData("struct V { ..Author[int] }", "'Author' takes no type arguments")]
  public void AWrongEmbed_IsReported(string declaration, string message)
  {
    Assert.Contains(message, Messages(Shapes + declaration));
  }

  [Fact]
  public void AStructOfAnotherModule_IsEmbeddedWithItsTypesNamedHere()
  {
    File.WriteAllText(Path.Combine(_folder, "fors.project"), "Project(name: \"e\")");
    File.WriteAllText(Path.Combine(_folder, "entities.fors"), """
      use std.time.timestamps.Timestamp

      pub struct Tag { name: string }
      pub struct Article { id: string, tags: [Tag], at: Timestamp? = none }
      """);
    var main = Path.Combine(_folder, "main.fors");

    Assert.Equal("V(id: \"a\", tags: [Tag(name: \"x\")], at: none, extra: 1)\n", Run("""
      use entities
      struct V { ..entities.Article, extra: int }
      V(id: "a", tags: [entities.Tag(name: "x")], extra: 1) >> print
      """, main));

    var errors = Errors("""
      use entities.Article
      struct V { ..Article }
      """, main);
    var error = Assert.Single(errors);
    Assert.Equal("Article's fields use 'Tag', which this file can't name", error.Message);
    Assert.Equal("Add 'use entities.Tag'", Assert.Single(error.FixList).Title);
  }

  [Fact]
  public void APrivateStruct_CantBeEmbeddedFromAnotherModule()
  {
    File.WriteAllText(Path.Combine(_folder, "fors.project"), "Project(name: \"e\")");
    File.WriteAllText(Path.Combine(_folder, "entities.fors"), "pub struct Open { x: int }\nstruct Closed { x: int }\n");

    Assert.Contains("'Closed' is private in entities",
      Errors("use entities\nstruct V { ..entities.Closed }", Path.Combine(_folder, "main.fors")).Select(e => e.Message));
  }

  [Fact]
  public void AnEmbeddedStructsUse_CountsAsUsed()
  {
    var result = Pipeline.Compile("use std.time.timestamps.Timestamp\nstruct V { ..Timestamp, x: int }");

    Assert.Empty(result.Diagnostics);
    Assert.DoesNotContain(result.Warnings, w => w.Message.Contains("never used", StringComparison.Ordinal));
  }

  [Fact]
  public void ASpread_FillsTheFieldsNothingNames()
  {
    Assert.Equal("""
      Article(id: "a", title: "new", body: "b", author_id: none)
      Article(id: "a", title: "t", body: "b", author_id: none)

      """, Run(Shapes + """
      struct View { ..Article, author: Author? = none }
      Article(id: "a", title: "t", body: "b") -> article
      View(..article, title: "new") -> view
      Article(..view without(author)) >> print
      Article(..View(..article) without(author)) >> print
      """));
  }

  [Fact]
  public void SeveralSpreads_FillFromEach()
  {
    Assert.Equal("Both(a: 1, b: 2, c: 3)\n", Run("""
      struct A { a: int }
      struct B { b: int }
      struct Both { a: int, b: int, c: int }
      Both(..A(a: 1), ..B(b: 2), c: 3) >> print
      """));
  }

  [Fact]
  public void ASpreadsValue_IsWorkedOutOnce()
  {
    Assert.Equal("made\nP(x: 1, y: 2)\n", Run("""
      struct P { x: int, y: int }
      fn make(): P { "made" >> print
      P(x: 1, y: 2) }
      P(..make()) >> print
      """));
  }

  [Fact]
  public void ALambda_CopiesAValueOnlyASpreadReads()
  {
    Assert.Equal("P(x: 1, y: 5)\n", Run("""
      struct P { x: int, y: int }
      fn shift(p: P): fn(int): P { fn(y) { P(..p, y: y) } }
      P(x: 1, y: 2) >> shift -> f
      f(5) >> print
      """));
  }

  [Fact]
  public void AFieldTheTargetLacks_MustBeLeftOut()
  {
    const string source = Shapes + """
      struct View { ..Article, author: Author? = none }
      View(id: "a", title: "t") -> view
      Article(..view) >> print
      """;
    var error = Assert.Single(Errors(source));

    Assert.Equal("Article has no field for 'author'", error.Message);
    var fix = Assert.Single(error.FixList);
    var change = Assert.Single(fix.Changes);
    var fixedSource = source[..change.Span.Start.Index] + change.NewText + source[change.Span.End.Index..];
    Assert.Contains("Article(..view without(author))", fixedSource);
    Assert.Empty(Errors(fixedSource));
  }

  [Theory]
  [InlineData("struct A { x: int }\nstruct B { x: int }\nstruct T { x: int }\nT(..A(x: 1), ..B(x: 2))",
    "'x' comes from more than one spread")]
  [InlineData("struct A { x: int }\nstruct T { x: string }\nT(..A(x: 1))", "'x' is int in A, but string in T")]
  [InlineData("struct A { x: int }\nA(..A(x: 1) without(y))", "A has no field 'y' to leave out")]
  [InlineData("struct A { x: int }\n5 -> n\nA(..n)", "a spread takes a struct, found int")]
  [InlineData("struct A { x: int }\nprint(..A(x: 1))", "a spread ('..x') only goes among a struct's fields when making one")]
  [InlineData("struct A { x: int }\nA(x: 1) with(..A(x: 2))", "a spread ('..x') only goes among a struct's fields when making one")]
  public void AWrongSpread_IsReported(string source, string message)
  {
    var messages = Messages(source);

    Assert.Contains(message, messages);
    Assert.DoesNotContain(messages, m => m.Contains("isn't supported", StringComparison.Ordinal));
  }

  [Fact]
  public void TheOutline_ListsOnlyTheFieldsWrittenInAStruct()
  {
    var outline = Pipeline.Analyze(Shapes + "struct View { ..Article, author: Author? = none }").Outline;

    var view = outline.Single(i => i.Name == "View");
    Assert.Equal(["author"], view.Children.Select(c => c.Name));
  }

  [Fact]
  public void TheFormatter_WritesEmbedsAndSpreadsTight()
  {
    var result = Pipeline.Format("struct A { x: int }\nstruct V {\n  .. A   without( x ),\n  y: int\n}\nV( ..  A(x: 1) without(x),y: 2) >> print\n");

    Assert.Equal("struct A { x: int }\nstruct V {\n  ..A without(x),\n  y: int\n}\nV(..A(x: 1) without(x), y: 2) >> print\n",
      result.Text);
  }
}
