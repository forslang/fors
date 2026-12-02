using System.Globalization;
using System.Runtime.CompilerServices;

namespace Fors.Tests;

// Tests build Fors source and expected text with string interpolation, which
// formats numbers in the current culture. Under Swedish settings .NET writes
// a negative number with U+2212 rather than '-', which Fors doesn't read as a
// minus, so the tests run in the invariant culture whatever the machine uses.
internal static class InvariantCulture
{
  [ModuleInitializer]
  internal static void Use()
  {
    CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
    CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
    CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
    CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
  }
}
