using System.Globalization;

namespace Fors.Runtime.Natives;

// std.floats: what needs .NET's maths library or a float's bits. abs, min,
// max and clamp are std.math's and sum std.lists's, through the traits;
// close is written in Fors in Std/floats.fors.
internal static class StdFloats
{
  private const string Module = Modules.Floats;

  public static readonly IReadOnlyList<NativeFunctionObject> Functions =
  [
    Unary("sqrt", Math.Sqrt),
    Unary("exp", Math.Exp),
    Unary("ln", Math.Log),
    Unary("log10", Math.Log10),
    Unary("log2", Math.Log2),
    Unary("sin", Math.Sin),
    Unary("cos", Math.Cos),
    Unary("tan", Math.Tan),
    Unary("asin", Math.Asin),
    Unary("acos", Math.Acos),
    Unary("atan", Math.Atan),

    Native("atan2", 2, (_, arguments) => Value.Float(Math.Atan2(arguments[0].AsFloat, arguments[1].AsFloat))),

    Native("pow", 2, (_, arguments) => Value.Float(Math.Pow(arguments[0].AsFloat, arguments[1].AsFloat))),

    Native("pi", 0, (_, _) => Value.Float(Math.PI)),

    Native("e", 0, (_, _) => Value.Float(Math.E)),

    // To an int, so the result can index and count; only a number an int
    // can hold, as int(x) takes.
    ToInt("floor", Math.Floor),
    ToInt("ceil", Math.Ceiling),
    // Halfway rounds away from zero, as people round (2.5 is 3, -2.5 is -3).
    ToInt("round", x => Math.Round(x, MidpointRounding.AwayFromZero)),

    Native("is_nan", 1, (_, arguments) => Value.Bool(double.IsNaN(arguments[0].AsFloat))),

    Native("is_finite", 1, (_, arguments) => Value.Bool(double.IsFinite(arguments[0].AsFloat))),

    Native("format", 2, (_, arguments) =>
    {
      var number = arguments[0].AsFloat;
      var decimals = arguments[1].AsInt;
      if (decimals is < 0 or > 100)
      {
        throw new RuntimeError($"can't show {decimals} decimals (0 to 100)");
      }

      return Value.String(double.IsFinite(number)
        ? number.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
        : Floats.Format(number));
    }),
  ];

  private static NativeFunctionObject Unary(string name, Func<double, double> function) =>
    Native(name, 1, (_, arguments) => Value.Float(function(arguments[0].AsFloat)));

  private static NativeFunctionObject ToInt(string name, Func<double, double> function) =>
    Native(name, 1, (_, arguments) =>
    {
      var number = function(arguments[0].AsFloat);
      return number is >= -9223372036854775808.0 and < 9223372036854775808.0
        ? Value.Int((long)number)
        : throw new RuntimeError($"can't convert {Floats.Format(number)} to int");
    });

  private static NativeFunctionObject Native(string name, int arity, NativeBody implementation) =>
    new(name, arity, implementation, Module);
}
