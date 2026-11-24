namespace Fors.Tests;

// http.file gives the file a request's path names inside a folder, with a
// content type from its extension, or none; what then is the program's to
// say with `??`. It never reaches out of the folder.
public sealed class HttpFileTests : IDisposable
{
  private readonly string _folder = Directory.CreateTempSubdirectory("fors-files-").FullName;

  public HttpFileTests()
  {
    Directory.CreateDirectory(Path.Combine(_folder, "dist", "assets"));
    Directory.CreateDirectory(Path.Combine(_folder, "dist", "docs"));
    File.WriteAllText(Path.Combine(_folder, "dist", "index.html"), "<h1>app</h1>");
    File.WriteAllText(Path.Combine(_folder, "dist", "assets", "app.js"), "run()");
    File.WriteAllText(Path.Combine(_folder, "dist", "assets", "Logo.SVG"), "<svg/>");
    File.WriteAllBytes(Path.Combine(_folder, "dist", "assets", "blob.bin"), [0, 255]);
    File.WriteAllText(Path.Combine(_folder, "dist", "docs", "index.html"), "docs");
    File.WriteAllText(Path.Combine(_folder, "secret.txt"), "secret");
  }

  public void Dispose() => Directory.Delete(_folder, recursive: true);

  private string Dist => Path.Combine(_folder, "dist").Replace('\\', '/');

  // the response the expression gives for a request of the target
  private string Serve(string target, string answer)
  {
    var source = $$"""
      use std.http
      use std.http.Method
      http.request(Get, "{{target}}") -> request
      {{answer.Replace("DIST", Dist)}} -> r
      "{r.status} {r.headers >> get_or("content-type", "-")} {r.body >> std.binary.to_text ?? "(bytes)"}" >> print
      """;
    var output = new StringWriter { NewLine = "\n" };
    var errors = Pipeline.Run(source, output);
    Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => e.Message)));
    return output.ToString().TrimEnd('\n');
  }

  private const string FromFolder = "request >> http.file(\"DIST\") ?? http.not_found()";

  private const string WithIndex =
    "request >> http.file(\"DIST\") ?? (\"DIST/index.html\" >> http.file_at) ?? http.not_found()";

  [Theory]
  [InlineData("/", "200 text/html; charset=utf-8 <h1>app</h1>")]
  [InlineData("/assets/app.js", "200 text/javascript; charset=utf-8 run()")]
  [InlineData("/assets/Logo.SVG", "200 image/svg+xml <svg/>")]
  [InlineData("/assets/blob.bin", "200 application/octet-stream (bytes)")]
  [InlineData("/docs", "200 text/html; charset=utf-8 docs")]
  [InlineData("/missing.js", "404 text/plain; charset=utf-8 not found")]
  [InlineData("/articles/1", "404 text/plain; charset=utf-8 not found")]
  public void File_GivesWhatThePathNames(string target, string expected)
  {
    Assert.Equal(expected, Serve(target, FromFolder));
  }

  [Fact]
  public void AFallback_IsTheProgramsOwn()
  {
    Assert.Equal("200 text/html; charset=utf-8 <h1>app</h1>", Serve("/articles/1", WithIndex));
    Assert.Equal("200 text/javascript; charset=utf-8 run()", Serve("/assets/app.js", WithIndex));
  }

  [Fact]
  public void FileAt_GivesOneFileOrNone()
  {
    Assert.Equal("200 text/javascript; charset=utf-8 run()",
      Serve("/", "\"DIST/assets/app.js\" >> http.file_at ?? http.not_found()"));
    Assert.Equal("404 text/plain; charset=utf-8 not found", Serve("/", "\"DIST/assets\" >> http.file_at ?? http.not_found()"));
  }

  [Theory]
  [InlineData("a/b.HTML", "text/html; charset=utf-8")]
  [InlineData("x.woff2", "font/woff2")]
  [InlineData("noext", "application/octet-stream")]
  [InlineData(".gitignore", "application/octet-stream")]
  public void ContentType_ComesFromTheExtension(string path, string expected)
  {
    var output = new StringWriter { NewLine = "\n" };
    Assert.Empty(Pipeline.Run($"use std.http\n\"{path}\" >> http.content_type >> print", output));
    Assert.Equal(expected + "\n", output.ToString());
  }

  [Theory]
  [InlineData("/../secret.txt")]
  [InlineData("/assets/../../secret.txt")]
  [InlineData("/%2e%2e/secret.txt")]
  [InlineData("/assets/..%2F..%2Fsecret.txt")]
  [InlineData("/assets/..%5C..%5Csecret.txt")]
  [InlineData("/./index.html")]
  public void APathReachingOutOfTheFolder_GivesNone(string target)
  {
    Assert.StartsWith("404 ", Serve(target, FromFolder));
  }
}
