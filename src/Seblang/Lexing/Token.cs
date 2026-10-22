namespace Seblang.Lexing;

public record Token(TokenKind Kind, string Text, object? Value, Span Span);
