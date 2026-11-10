namespace Fors.Lexing;

public enum TokenKind
{
  // Values
  Identifier,
  Int,
  String,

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
