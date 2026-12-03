using Fors.Runtime.Natives;

namespace Fors.Runtime;

internal static class Builtins
{
  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    .. Prelude.Functions,
    .. Strings.Functions,
    .. Maps.Functions,
    .. Lists.Functions,
    .. StdMath.Functions,
    .. StdFloats.Functions,
    .. Project.Functions,
    .. SystemCalls.Functions,
    .. Sets.Functions,
    .. Binary.Functions,
    .. Reflect.Functions,
    .. Bits.Functions,
    .. Js.Functions,
  ];
}
