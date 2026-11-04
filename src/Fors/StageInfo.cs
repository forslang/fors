namespace Fors;

// A pipe stage and the type it gives (a piped call, a `for` or a `then`),
// for the editor's type hints: End is where the stage's text ends, Type the
// type as code. Stages whose type the checker doesn't know are left out.
public sealed record StageInfo(Position End, string Type);
