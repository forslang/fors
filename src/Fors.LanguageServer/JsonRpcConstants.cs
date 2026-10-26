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
  }
}
