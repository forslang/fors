namespace Fors.Lexing;

public enum TokenKind
{
  // Values
  Identifier,
  Int,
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
  Arrow,
  Dot,
  DotDot,
  DotDotEqual,
  EqualEqual,
  AmpAmp,
  BarBar,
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
  Native
}
