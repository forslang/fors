namespace Seblang.Lexing;

internal record LexerResult(IReadOnlyList<Token> Tokens, IReadOnlyList<Token> Comments);
