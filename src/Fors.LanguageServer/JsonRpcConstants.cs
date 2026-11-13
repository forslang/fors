namespace Fors.LanguageServer;

internal static class JsonRpcConstants
{
  public const string Version = "2.0";

  public static class ErrorCodes
  {
    public const int MethodNotFound = -32601;

    public const int ParseError = -32700;

    public const int InvalidRequest = -32600;

    public const int NotInitialized = -32002;

    // A bug in the server while handling a request.
    public const int InternalError = -32603;

    // A request that was understood but can't be done, such as a rename to
    // a name that isn't one; the message says why, and the editor shows it.
    public const int RequestFailed = -32803;
  }
}
