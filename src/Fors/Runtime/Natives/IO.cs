namespace Fors.Runtime.Natives;

internal static class IO
{
  private const string Module = Modules.IO;

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    Native("read_file", 1, (_, arguments) =>
    {
      var filepath = arguments[0].AsString;
      return Value.String(ReadFile(filepath));
    }),
  ];

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation)
  {
    return new NativeFunctionObject(name, arity, implementation, Module);
  }

  private static string ReadFile(string filepath)
  {
    if (Directory.Exists(filepath))
    {
      throw new RuntimeError($"\"{filepath}\" is a directory, not a file");
    }

    try
    {
      return File.ReadAllText(filepath);
    }
    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
    {
      throw new RuntimeError($"\"{filepath}\" not found");
    }
    catch (UnauthorizedAccessException)
    {
      throw new RuntimeError($"can't read \"{filepath}\": permission denied");
    }
    catch (IOException ex)
    {
      throw new RuntimeError($"can't read \"{filepath}\": {ex.Message}");
    }
    catch (ArgumentException)
    {
      throw new RuntimeError($"can't read \"{filepath}\": invalid path");
    }
  }
}
