namespace Fors.Lexing;

public enum TokenKind
{
  // Values
  Identifier,
  Int,
  Float,
  String,

  // An interpolated string, "a {x} b {y} c", is split around its
  // expressions: StringStart is `"a {`, StringMiddle `} b {`, StringEnd
  // `} c"`, each holding its text as the value, with the expressions'
  // own tokens in between.
  StringStart,
  StringMiddle,
  StringEnd,

  // Keywords
  Fn,
  For,
  If,
  Else,
  While,
  Continue,
  Break,
  Return,
  True,
  False,
  Mut,
  NoneKeyword,
  Then,
  Use,

  // Operators
  Pipe,
  // `?>>`: a pipe stage that is skipped when the value is none.
  QuestionPipe,
  // `??`: the value, or a fallback when it is none.
  QuestionQuestion,
  // `?` after a type: `int?`, an int or none.
  Question,
  Arrow,
  Dot,
  DotDot,
  DotDotEqual,
  EqualEqual,
  AmpAmp,
  BarBar,
  // `|` between a match arm's alternatives: `Red | Green { … }`.
  Bar,
  Bang,
  Percent,
  PlusPlus,
  FatArrow,
  Plus,
  Minus,
  Star,
  Slash,
  Less,
  Greater,
  LessEqual,
  GreaterEqual,
  BangEqual,

  // Punctuation
  LeftParen,
  RightParen,
  LeftBrace,
  RightBrace,
  LeftBracket,
  RightBracket,
  Colon,
  Comma,

  // Special
  Newline,
  Terminator,
  EOF,
  Error,
  Comment,
  Native,
  Struct,
  With,
  Pub,
  Enum,
  Match,
  Trait,
  Impl,
  // A lone `=`, only meaningful before a struct field's default value.
  Equal,
  // `@`, starting an attribute: `@Range(min: 13)`.
  At,
  // `comptime`, before an expression worked out while compiling.
  Comptime,
}
