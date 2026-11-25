using System.CommandLine;

namespace Fors.Cli.Commands;

// `fors doc <folder>`: writes the standard library's reference as Markdown
// pages, a page per module and an overview, made from the doc comments in
// its own files (what hover shows). A page `fors doc` wrote before that is
// no longer made is removed; nothing else in the folder is touched.
public class DocCommand : Command
{
  private readonly Argument<string> _folder = new("folder")
  {
    Description = "where to write the pages (the docs site's reference/std folder)",
  };

  public DocCommand() : base("doc", "writes the standard library's reference as Markdown pages")
  {
    Add(_folder);
    SetAction(Run);
  }

  private int Run(ParseResult result)
  {
    var folder = result.GetRequiredValue(_folder);
    var pages = Pipeline.StandardLibraryPages();
    if (pages.Count == 0)
    {
      ConsoleWriter.Fail($"no standard library found in {Pipeline.StandardLibraryFolder}");
      return ExitCode.Failure;
    }

    try
    {
      var written = new HashSet<string>(StringComparer.Ordinal);
      foreach (var page in pages)
      {
        var path = Path.GetFullPath(Path.Combine(folder, page.Path));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, page.Content);
        written.Add(path);
      }

      // pages this command made before, for modules that are gone
      foreach (var stale in Directory.EnumerateFiles(folder, "*.md", SearchOption.AllDirectories)
                 .Select(Path.GetFullPath)
                 .Where(p => !written.Contains(p) && File.ReadAllText(p).Contains(Pipeline.GeneratedMarker)))
      {
        File.Delete(stale);
      }

      Console.WriteLine($"wrote {pages.Count} pages to {folder}");
      return ExitCode.Success;
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
      ConsoleWriter.Fail($"can't write the reference: {exception.Message}");
      return ExitCode.Failure;
    }
  }
}
