namespace Seblang.Lexing;

internal record Token(TokenKind Kind, string Text, object? Value, Span Span);
