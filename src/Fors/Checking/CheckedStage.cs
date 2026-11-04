namespace Fors.Checking;

// A pipe stage (a piped call, a `for` or a `then`) and the type it gives,
// for the editor's type hints. End is where the stage's text ends.
internal sealed record CheckedStage(Position End, TypeSymbol Type);
