namespace Fors.LanguageServer.Protocol;

// the result type of response whose result is always null; it can't be created, so null is its only value
// ReSharper disable once ClassCannotBeInstantiated
internal sealed class NullResult
{
  private NullResult()
  {
  }
}
