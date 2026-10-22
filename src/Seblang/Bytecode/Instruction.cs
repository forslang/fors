namespace Seblang.Bytecode;

internal readonly record struct Instruction(OpCode Op, int Operand = 0);
