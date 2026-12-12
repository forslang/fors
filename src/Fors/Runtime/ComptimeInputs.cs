using System.Security.Cryptography;
using System.Text;

namespace Fors.Runtime;

// What a comptime run read from outside the program: each file, folder and
// environment variable, and what it found there, so a cached result is used
// again only while they are unchanged. A run that reads the clock can't be
// repeated, so it isn't cached. Recorded by the natives that read, on the
// thread running comptime code (Current is null anywhere else).
internal sealed class ComptimeInputs
{
  [ThreadStatic] public static ComptimeInputs? Current;

  public Dictionary<(string Kind, string Key), string> Facts { get; } = [];

  public bool Unrepeatable { get; private set; }

  public static void Record(string kind, string key)
  {
    if (Current is not { } inputs)
    {
      return;
    }

    if (kind != "env")
    {
      key = FullPath(key);
    }

    inputs.Facts.TryAdd((kind, key), Fact(kind, key));
  }

  public static void ReadsTheClock()
  {
    if (Current is { } inputs)
    {
      inputs.Unrepeatable = true;
    }
  }

  // What is there now: a file's contents (as a hash), what a path is, a
  // folder's names, an environment variable's value.
  public static string Fact(string kind, string key)
  {
    try
    {
      return kind switch
      {
        "file" => File.Exists(key)
          ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(key)))
          : Directory.Exists(key) ? "directory" : "none",
        "kind" => File.Exists(key) ? "file" : Directory.Exists(key) ? "directory" : "none",
        "dir" => Directory.Exists(key)
          ? string.Join('\0', Directory.EnumerateFileSystemEntries(key).Select(Path.GetFileName).Order(StringComparer.Ordinal))
          : "none",
        "env" => Environment.GetEnvironmentVariable(key) ?? "\0",
        "link" => new FileInfo(key).LinkTarget ?? "\0",
        _ => "",
      };
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
    {
      return "unreadable";
    }
  }

  private static string FullPath(string path)
  {
    try
    {
      return Path.GetFullPath(path);
    }
    catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
    {
      return path;
    }
  }

  public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
