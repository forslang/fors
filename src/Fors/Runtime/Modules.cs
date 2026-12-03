namespace Fors.Runtime;

internal static class Modules
{
  public const string Root = "std";

  public const string Strings = $"{Root}.strings";

  public const string Maps = $"{Root}.maps";

  public const string Lists = $"{Root}.lists";

  public const string Math = $"{Root}.math";

  public const string Floats = $"{Root}.floats";

  public const string Bits = $"{Root}.bits";
  public const string Js = $"{Root}.js";

  public const string Sets = $"{Root}.sets";

  public const string Reflect = $"{Root}.reflect";

  // Bytes: `binary`, since a module named like the prelude's `bytes`
  // couldn't be used whole.
  public const string Binary = $"{Root}.binary";

  public const string Project = $"{Root}.project";

  // The operating system's primitives, only for the standard library.
  public const string System = $"{Root}.system";
}
