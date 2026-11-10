namespace Fors.Runtime.Natives;

internal static class Project
{
  private const string Module = Modules.Project;

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    // A path from the project's folder, decided when the program was
    // compiled, so it doesn't depend on where the program is run from.
    new("path", 1, (context, arguments) =>
    {
      var relative = arguments[0].AsString;
      try
      {
        return Value.String(context.ProjectFolder is { } folder
          ? Path.GetFullPath(relative, folder)
          : Path.GetFullPath(relative));
      }
      catch (ArgumentException)
      {
        throw new RuntimeError($"\"{relative}\" is not a path");
      }
    }, Module),
  ];
}
