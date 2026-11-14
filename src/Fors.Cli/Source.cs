using System.Diagnostics.CodeAnalysis;

namespace Fors.Cli;

public static class Source
{
  public static bool TryRead(string filepath, [NotNullWhen(true)] out string? source,
    [NotNullWhen(false)] out string? error)
  {
    return TryRead(File.ReadAllText, filepath, out source, out error);
  }

  public static bool TryReadBytes(string filepath, [NotNullWhen(true)] out byte[]? bytes,
    [NotNullWhen(false)] out string? error)
  {
    return TryRead(File.ReadAllBytes, filepath, out bytes, out error);
  }

  private static bool TryRead<T>(Func<string, T> read, string filepath, [NotNullWhen(true)] out T? result,
    [NotNullWhen(false)] out string? error) where T : notnull
  {
    if (Directory.Exists(filepath))
    {
      result = default;
      error = $"'{filepath}' is a directory, not a file";
      return false;
    }

    try
    {
      result = read(filepath);
      error = null;
      return true;
    }
    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
    {
      result = default;
      error = $"'{filepath}' not found";
      return false;
    }
    catch (UnauthorizedAccessException)
    {
      result = default;
      error = $"can't read '{filepath}': permission denied";
      return false;
    }
    catch (IOException ex)
    {
      result = default;
      error = $"can't read '{filepath}': {ex.Message}";
      return false;
    }
    catch (ArgumentException)
    {
      // an empty path, or one with a character no path may hold
      result = default;
      error = $"'{filepath}' is not a path";
      return false;
    }
  }
}
