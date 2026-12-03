using Fors.Compiling;

namespace Fors.LanguageServer;

// What analysing or compiling a document gave, kept until a document opens,
// changes or closes. After a keystroke the editor sends the change and then
// asks for highlighting, inlay hints, code actions, the outline and code
// lenses; each used to analyse the file (and every module and package it
// uses) again, so they now share one analysis. A result depends on the
// other open documents too (a module being edited is read from the
// editor), so any change to any of them forgets every result. Files that
// change on disk without the editor are seen at the next change.
internal partial class LanguageServer
{
  private readonly Dictionary<(string? Path, bool Project, string Text), AnalysisResult> _analyses = [];
  private readonly Dictionary<(string Uri, string Text), CompileResult> _compiles = [];

  // A document opened, changed or closed: what was worked out may be out
  // of date.
  private void ForgetResults()
  {
    _analyses.Clear();
    _compiles.Clear();
  }

  private AnalysisResult AnalyzeOnce(string text, string? path, bool project = false)
  {
    var key = (path, project, text);
    if (!_analyses.TryGetValue(key, out var analysis))
    {
      analysis = project ? Pipeline.AnalyzeProject(text) : Pipeline.Analyze(text, path, ReadOpen);
      _analyses[key] = analysis;
    }

    return analysis;
  }

  // comptime code isn't run for the editor. The same check describes the
  // file for the requests that follow a change, so a change checks it once.
  private CompileResult CompileOnce(string uri, string text)
  {
    var key = (uri, text);
    if (!_compiles.TryGetValue(key, out var compiled))
    {
      var path = PathOf(uri);
      (compiled, var analysis) = Pipeline.CompileAndAnalyze(text, SourceKindOf(uri), path, ReadOpen);
      _compiles[key] = compiled;
      _analyses.TryAdd((path, false, text), analysis);
    }

    return compiled;
  }
}
