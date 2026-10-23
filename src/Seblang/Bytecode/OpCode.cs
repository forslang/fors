namespace Seblang.Bytecode;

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
  Print,
  SetGlobal,
  GetGlobal,
  SetLocal,
  GetLocal,
  Jump,
  JumpIfFalse,
  PopUnder,
}
