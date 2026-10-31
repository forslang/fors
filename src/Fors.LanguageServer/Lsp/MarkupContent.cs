namespace Fors.LanguageServer.Lsp;

internal record MarkupContent(string Value)
{
  public string Kind => "markdown";
}
