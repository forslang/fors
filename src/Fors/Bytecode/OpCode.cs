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
  // Pops n values and the EnumCase constant pushed before them, and pushes
  // a value of that case.
  MakeVariant,
  // Replaces the value on top with whether it is of the case in the
  // EnumCase constant.
  IsCase,
  // Replaces the enum value on top with its value at the operand's place.
  GetCaseValue,
  // Stops the program: no arm of a match fits the value on top.
  NoMatch,
  // Pops n values and pushes a tuple of them, in the order pushed.
  MakeTuple,
  // Replaces the tuple on top with its item at the operand's place.
  GetTupleItem,
  // One round of a `for`: with the loop's iterable, index and buffer on top
  // of the stack, pushes the item at the index and counts the index on, or
  // jumps to the operand when the items have run out.
  ForNext,
  // A call that is the last thing a function does: as Call, but the callee
  // and its arguments take the current frame's place instead of a new
  // frame, so recursion in tail position runs in constant stack.
  TailCall,
  // A match's first arms as one table: the operand counts the pairs of a
  // Constant (a literal, or an enum case) and a Jump (to that arm's body)
  // that follow it, which are read as data and never run. Jumps to the arm
  // whose key the value on top of the stack is, or past the pairs when no
  // arm in the table fits; the value stays on the stack.
  MatchSwitch,

  // Pops a value and a function just made, and puts the value among the
  // function's copied values at the operand's place: how local functions
  // that call each other get the ones made after them (it is only used right
  // after they are made, before any of them runs).
  SetCapture,

  // Pops a type's name and a function: the function is that struct's or
  // enum's order written by hand (`impl Ordered for Card`), which `<`,
  // sort and map and set keys then use. Run once, as the program starts.
  RegisterOrder,

  // A statement starts here: only in a program compiled for the debugger,
  // which may pause before it. The operand is the statement's entry in its
  // chunk's debug info (the locals visible there, ChunkDebug.Scopes).
  Statement,

  // A list pattern's item: replaces the list on top with its item at the
  // operand's place, counted from the end when negative (-1 the last). The
  // list pattern has checked the length first.
  ListItem,

  // A list pattern's `..rest`: pops a count n and a list, and pushes the
  // list's items between the first operand ones and the last n, sharing its
  // storage.
  ListRest,

  // A range given where a list is wanted (`0..6 >> std.lists.find(…)`):
  // replaces the range on top with a list of its ints.
  RangeToList,

  // `?` in top-level code, which has no function to pass a failure to:
  // pops the value (an Err, or none) and stops the program with it, after
  // the text in the operand's constant (`'?' found `).
  FailWithValue,
}
