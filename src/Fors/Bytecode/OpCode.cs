namespace Fors.Bytecode;

internal enum OpCode
{
  Constant,
  Add,
  Subtract,
  Multiply,
  Divide,
  Remainder,
  Concat,
  Equal,
  NotEqual,
  Less,
  LessEqual,
  Greater,
  GreaterEqual,
  Negate,
  Not,
  Pop,
  SetGlobal,
  GetGlobal,
  SetLocal,
  GetLocal,
  Jump,
  JumpIfFalse,
  PopUnder,
  MakeList,
  MakeRange,
  NewBuffer,
  Append,
  FinishList,
  Length,
  GetItem,
  Return,
  Call,
  MakeMap,
  GetCapture,
  MakeClosure,
  Interpolate,
  // Jumps keeping the top value when it isn't none; otherwise pops it and
  // goes on. Its stack effect is counted for going on.
  JumpIfNotNone,
  // Jumps when the top value is none, keeping it either way.
  JumpIfNone,
  // Pops n values and the StructCreation constant pushed before them, and
  // pushes the struct.
  MakeStruct,
  // Replaces the struct on top with the field named by the string constant.
  GetField,
  // Pops a value and a struct, and pushes a copy with the named field set.
  SetField,
  // Writes the top value, keeping it, to the debug writer with the label
  // in the string constant: a pipe stage, for `fors run --trace`.
  Trace,
}
