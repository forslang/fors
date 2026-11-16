import os

NAME, KEYWORD, NUMBER, TEXT, OPERATOR, COMMENT, NEWLINE = range(7)

KEYWORDS = {
    "fn", "native", "mut", "if", "else", "while", "for", "then", "break", "continue", "return",
    "match", "use", "pub", "struct", "enum", "true", "false", "none", "test", "impl", "trait",
}
PAIRS = {">>", "->", "=>", "==", "!=", "<=", ">=", "&&", "||", "..", "++", "?>", "??"}


class Token:
    __slots__ = ("kind", "text")

    def __init__(self, kind, text):
        self.kind = kind
        self.text = text


def is_digit(c):
    return c != "" and 48 <= ord(c) <= 57


def is_name_start(c):
    if c == "":
        return False
    n = ord(c)
    return 97 <= n <= 122 or 65 <= n <= 90 or n == 95


def is_name_char(c):
    return is_name_start(c) or is_digit(c)


def tokenize(source):
    cs = list(source)
    count = len(cs)

    def at(i):
        return cs[i] if i < count else ""

    tokens = []
    i = 0
    while i < count:
        c = cs[i]
        start = i
        if c == "\n":
            tokens.append(Token(NEWLINE, c))
            i += 1
        elif c == " " or c == "\t":
            i += 1
        elif c == "#":
            while i < count and at(i) != "\n":
                i += 1
            tokens.append(Token(COMMENT, "".join(cs[start:i])))
        elif c == '"':
            i += 1
            while i < count and at(i) != '"' and at(i) != "\n":
                i += 2 if at(i) == "\\" else 1
            if at(i) == '"':
                i += 1
            tokens.append(Token(TEXT, "".join(cs[start:i])))
        elif is_digit(c):
            while is_digit(at(i)):
                i += 1
            tokens.append(Token(NUMBER, "".join(cs[start:i])))
        elif is_name_start(c):
            while is_name_char(at(i)):
                i += 1
            name = "".join(cs[start:i])
            tokens.append(Token(KEYWORD if name in KEYWORDS else NAME, name))
        else:
            i += 2 if c + at(i + 1) in PAIRS else 1
            tokens.append(Token(OPERATOR, "".join(cs[start:i])))
    return tokens


def main():
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "lexing.input")
    with open(path, encoding="utf-8", newline="") as file:
        source = file.read()
    counts = [0] * 7
    characters = 0
    for _ in range(20):
        for token in tokenize(source):
            characters += len(token.text)
            counts[token.kind] += 1
    print("[" + ", ".join(str(n) for n in counts) + "]")
    print(characters)


main()
