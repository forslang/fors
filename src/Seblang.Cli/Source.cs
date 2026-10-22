using System.Diagnostics.CodeAnalysis;

namespace Seblang.Cli;

public static class Source
{
  public static bool TryRead(string filepath, [NotNullWhen(true)] out string? source,
    [NotNullWhen(false)] out string? error)
  {
    if (Directory.Exists(filepath))
    {
      source = null;
      error = $"'{filepath}' is a directory, not a file";
      return false;
    }

    try
    {
      source = File.ReadAllText(filepath);
      error = null;
      return true;
    }
    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
    {
      source = null;
      error = $"'{filepath}' not found";
      return false;
    }
    catch (UnauthorizedAccessException)
    {
      source = null;
      error = $"can't read '{filepath}': permission denied";
      return false;
    }
    catch (IOException ex)
    {
      source = null;
      error = $"can't read '{filepath}': {ex.Message}";
      return false;
    }
  }
}
