class CalcError(Exception):
    pass


class Number:
    __slots__ = ("value",)

    def __init__(self, value):
        self.value = value


PLUS, MINUS, STAR, SLASH, PERCENT, LEFT, RIGHT = "+", "-", "*", "/", "%", "(", ")"
DIGITS = "0123456789"


def tokenize(source):
    chars = list(source)
    i = 0
    tokens = []
    while i < len(chars):
        c = chars[i]
        if c in "+-*/%()":
            tokens.append(c)
        elif c in " \t":
            pass
        elif c in DIGITS:
            start = i
            while i < len(chars) and chars[i] in DIGITS:
                i += 1
            tokens.append(Number(int(source[start:i])))
            continue
        else:
            raise CalcError(f"unexpected '{c}'")
        i += 1
    return tokens


class Num:
    __slots__ = ("value",)

    def __init__(self, value):
        self.value = value


class Neg:
    __slots__ = ("expr",)

    def __init__(self, expr):
        self.expr = expr


class Binary:
    __slots__ = ("op", "left", "right")

    def __init__(self, op, left, right):
        self.op, self.left, self.right = op, left, right


def get(tokens, at):
    return tokens[at] if at < len(tokens) else None


def parse(tokens):
    expr, at = parse_expression(tokens, 0)
    if get(tokens, at) is not None:
        raise CalcError("expected end")
    return expr


def parse_factor(tokens, at):
    token = get(tokens, at)
    if isinstance(token, Number):
        return Num(token.value), at + 1
    if token == MINUS:
        expr, at = parse_factor(tokens, at + 1)
        return Neg(expr), at
    if token == LEFT:
        expr, at = parse_expression(tokens, at + 1)
        if get(tokens, at) != RIGHT:
            raise CalcError("expected ')'")
        return expr, at + 1
    raise CalcError("expected a number")


def parse_term(tokens, at):
    left, at = parse_factor(tokens, at)
    while get(tokens, at) in (STAR, SLASH, PERCENT):
        op = tokens[at]
        right, at = parse_factor(tokens, at + 1)
        left = Binary(op, left, right)
    return left, at


def parse_expression(tokens, at):
    left, at = parse_term(tokens, at)
    while get(tokens, at) in (PLUS, MINUS):
        op = tokens[at]
        right, at = parse_term(tokens, at + 1)
        left = Binary(op, left, right)
    return left, at


# Fors divides toward zero and gives a remainder with the left operand's sign.
def divide(a, b):
    q = abs(a) // abs(b)
    return q if (a < 0) == (b < 0) else -q


def evaluate(expr):
    if isinstance(expr, Num):
        return expr.value
    if isinstance(expr, Neg):
        return -evaluate(expr.expr)
    a = evaluate(expr.left)
    b = evaluate(expr.right)
    if expr.op == PLUS:
        return a + b
    if expr.op == MINUS:
        return a - b
    if expr.op == STAR:
        return a * b
    if b == 0:
        raise CalcError("divide by zero")
    if expr.op == SLASH:
        return divide(a, b)
    return a - b * divide(a, b)


def expression(i):
    return f"({i % 97} + 3) * ({i % 13} - 5) - -{i % 7} * 2 + {100 + i % 50} / ({i % 9} + 1) % 7 - ((({i % 11})))"


def main():
    total = 0
    failed = 0
    for i in range(20000):
        try:
            total += evaluate(parse(tokenize(expression(i))))
        except CalcError:
            failed += 1
    print(total)
    print(failed)


main()
