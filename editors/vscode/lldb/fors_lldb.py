"""Fors values in lldb, as Fors prints them, with their parts to expand.

A debug build describes each variable whose value isn't an int, a float or
a bool as a typedef named by its Fors type ("Health", "[int]") of a typedef
named by its type's descriptor ("desc.0f3a9c21be"), the constant the
runtime writes values of that type with, of a struct of the value's size
without members ("fors.pointer" for a value held by a pointer). For a
value of such a type:

- its summary has the paused program call the runtime's fors_debug_show
  with the descriptor and the value's address, and reads the text it gives
  back;
- its children come from the type's shape, a struct named
  "fors.<kind>.desc.<id>" (see the compiler's LlvmEmitter.DescribeShapes):
  a struct's fields, a tuple's elements, an optional's value's parts, a
  list's or a set's items, a map's values (named by their keys), an enum
  case's values. Each is a Fors value again, shown and expanded the same
  way.

It also evaluates Fors expressions in the paused program: breakpoints'
conditions and log messages (see stop_when, which the VS Code extension
sets on each breakpoint that has one), and watches and the debug console's
input, with the command `fors <expression>` (see fors_command).

Load it with `command script import <path to this file>`; the VS Code
extension does when it starts lldb-dap. A published fors has it next to
it, in runtime/lldb.
"""

import math
import re
import struct
import time

import lldb

# About how many bytes of a value to show: a long list or text is cut.
LIMIT = 400

# The most items of a list, a set or a map shown.
MOST_ITEMS = 1000

# Where a list's items start, after its header (count, length, room,
# descriptor); a map's or a set's length is where a list's is.
LIST_HEADER = 32
LENGTH_OFFSET = 8

# An enum case's number, after the block's count.
CASE_OFFSET = 8

DESCRIPTOR = re.compile(r"^desc\.[0-9a-z]+$")
KINDS = ("struct", "tuple", "optional", "list", "set", "map", "enum")


def __lldb_init_module(debugger, _internal_dict):
    debugger.HandleCommand(
        'type summary add --category fors --expand --python-function fors_lldb.summary --regex "^desc\\.[0-9a-z]+$"'
    )
    debugger.HandleCommand(
        'type synthetic add --category fors --python-class fors_lldb.Children --regex "^desc\\.[0-9a-z]+$"'
    )
    debugger.HandleCommand("type category enable fors")
    debugger.HandleCommand("command script add -o -f fors_lldb.fors_command fors")
    # the standard library's functions (named std.<module>.<name>) have their
    # lines, for the call stack, but stepping goes over them
    debugger.HandleCommand("settings set target.process.thread.step-avoid-regexp ^std\\.")


def _descriptor(sbtype):
    """The descriptor's name in the value's chain of typedefs, or None."""
    while sbtype.IsValid() and sbtype.IsTypedefType():
        if DESCRIPTOR.match(sbtype.GetName()):
            return sbtype.GetName()
        sbtype = sbtype.GetTypedefedType()
    return None


def _address(target, name):
    """The load address of the symbol, or None."""
    for context in target.FindSymbols(name):
        address = context.GetSymbol().GetStartAddress().GetLoadAddress(target)
        if address != lldb.LLDB_INVALID_ADDRESS:
            return address
    return None


_shapes = {}


def _shape(target, descriptor):
    """The kind of the type's shape and the shape, or None."""
    key = (target.GetExecutable().fullpath, descriptor)
    if key not in _shapes:
        _shapes[key] = None
        for kind in KINDS:
            found = target.FindFirstType(f"fors.{kind}.{descriptor}")
            if found.IsValid():
                _shapes[key] = (kind, found)
                break
    return _shapes[key]


def _members(sbtype):
    """A struct's members: (name, offset, type)."""
    fields = (sbtype.GetFieldAtIndex(i) for i in range(sbtype.GetNumberOfFields()))
    return [(f.GetName(), f.GetOffsetInBytes(), f.GetType()) for f in fields]


def _call(valobj, expression):
    """The unsigned result of a call in the paused program, or None."""
    process = valobj.GetTarget().GetProcess()
    options = lldb.SBExpressionOptions()
    options.SetLanguage(lldb.eLanguageTypeC)
    options.SetUnwindOnError(True)
    options.SetIgnoreBreakpoints(True)
    options.SetStopOthers(True)
    options.SetTryAllThreads(False)
    options.SetTimeoutInMicroSeconds(500_000)
    frame = valobj.GetFrame()
    if not frame.IsValid():
        frame = process.GetSelectedThread().GetSelectedFrame()
    result = frame.EvaluateExpression(expression, options)
    return None if result.GetError().Fail() else result.GetValueAsUnsigned(0)


def _read(process, address, size):
    """The unsigned number of `size` bytes at the address, or None."""
    error = lldb.SBError()
    value = process.ReadUnsignedFromMemory(address, size, error)
    return value if error.Success() else None


def _held(valobj):
    """Whether the value is held by a pointer, rather than in its slot."""
    return valobj.GetType().GetCanonicalType().GetName() == "fors.pointer"


def summary(valobj, _internal_dict):
    valobj = valobj.GetNonSyntheticValue()
    target = valobj.GetTarget()
    process = target.GetProcess()
    descriptor = _descriptor(valobj.GetType())
    slot = valobj.GetLoadAddress()
    if descriptor is None or slot == lldb.LLDB_INVALID_ADDRESS or not process.IsValid():
        return None

    if _held(valobj) and _read(process, slot, 8) == 0:
        # an optional's none; any other value is null before it is given one, or
        # after it was moved out at its last use
        return "none" if valobj.GetTypeName().endswith("?") else "(empty)"

    return _show(valobj, descriptor, slot, LIMIT)


def _show(valobj, descriptor, slot, limit):
    """The value as Fors prints it, about `limit` bytes of it, or None."""
    target = valobj.GetTarget()
    desc = _address(target, descriptor)
    show = _address(target, "fors_debug_show")
    if desc is None or show is None:
        return None

    text = _call(
        valobj,
        f"((const char *(*)(void *, void *, long)){show:#x})((void *){desc:#x}, (void *){slot:#x}, {limit})",
    )
    if text is None:
        return None

    error = lldb.SBError()
    shown = target.GetProcess().ReadCStringFromMemory(text, limit + 64 * 1024, error)
    return shown if error.Success() else None


class Children:
    """A Fors value's parts, from its type's shape."""

    def __init__(self, valobj, _internal_dict):
        self.valobj = valobj
        self.count = 0
        self.made = {}

    def update(self):
        self.count = 0
        self.made = {}
        self.inner = None
        valobj = self.valobj
        process = valobj.GetTarget().GetProcess()
        descriptor = _descriptor(valobj.GetType())
        slot = valobj.GetLoadAddress()
        if descriptor is None or slot == lldb.LLDB_INVALID_ADDRESS or not process.IsValid():
            return False
        found = _shape(valobj.GetTarget(), descriptor)
        if found is None:
            return False
        self.kind, shape = found
        self.members = _members(shape)
        # a block's address for a value held by a pointer, else its slot's
        self.base = _read(process, slot, 8) if _held(valobj) else slot
        if not self.base:
            return False

        if self.kind in ("struct", "tuple"):
            self.count = len(self.members)
        elif self.kind == "enum":
            case = _read(process, self.base + CASE_OFFSET, 8)
            if case is None or case >= len(self.members):
                return False
            self.members = _members(self.members[case][2])
            self.count = len(self.members)
        elif self.kind == "optional":
            name, offset, sbtype = self.members[0]
            if not _held(valobj) and not _read(process, slot, 1):
                return False
            inner = valobj.CreateValueFromAddress(name, slot + offset, sbtype)
            self.inner = inner.GetSyntheticValue() if inner.GetSyntheticValue().IsValid() else inner
            self.count = self.inner.GetNumChildren()
        else:
            length = _read(process, self.base + LENGTH_OFFSET, 8) or 0
            self.count = min(length, MOST_ITEMS)
        return False

    def num_children(self):
        return self.count

    def has_children(self):
        return self.count > 0

    def get_child_index(self, name):
        if self.kind in ("struct", "tuple", "enum"):
            names = [member[0] for member in self.members]
            return names.index(name) if name in names else -1
        if self.kind in ("list", "set"):
            numbered = re.fullmatch(r"\[([0-9]+)\]", name)
            return int(numbered.group(1)) if numbered and int(numbered.group(1)) < self.count else -1
        if self.kind == "optional" and self.inner is not None:
            return self.inner.GetIndexOfChildWithName(name)
        # a map's values are named by their keys, which takes finding them
        for index in range(self.count):
            child = self.get_child_at_index(index)
            if child is not None and child.GetName() == name:
                return index
        return -1

    def get_child_at_index(self, index):
        if index < 0 or index >= self.count:
            return None
        if index not in self.made:
            self.made[index] = self._child(index)
        return self.made[index]

    def _child(self, index):
        valobj = self.valobj
        if self.kind in ("struct", "tuple", "enum"):
            name, offset, sbtype = self.members[index]
            return valobj.CreateValueFromAddress(name, self.base + offset, sbtype)
        if self.kind == "optional":
            return self.inner.GetChildAtIndex(index)
        if self.kind == "list":
            _, _, sbtype = self.members[0]
            address = self.base + LIST_HEADER + index * sbtype.GetByteSize()
            return valobj.CreateValueFromAddress(f"[{index}]", address, sbtype)

        # a set's or a map's item, which only the runtime can find
        item = _address(valobj.GetTarget(), "fors_debug_item")
        address = item and _call(valobj, f"((void *(*)(void *, long)){item:#x})((void *){self.base:#x}, {index})")
        if not address:
            return None
        if self.kind == "set":
            _, offset, sbtype = self.members[0]
            return valobj.CreateValueFromAddress(f"[{index}]", address + offset, sbtype)

        if len(self.members) != 2:
            return None
        (_, key_offset, key_type), (_, value_offset, value_type) = self.members
        key = valobj.CreateValueFromAddress("key", address + key_offset, key_type)
        shown = key.GetSummary() or key.GetValue() or str(index)
        return valobj.CreateValueFromAddress(f"[{shown}]", address + value_offset, value_type)


# Fors expressions: breakpoints' conditions and log messages, watches and
# the debug console's input.
#
# An expression is evaluated over what the paused program holds, read
# from its memory: its variables (locals, parameters, then globals), their
# fields (`health.status`, `pair.0`), literals (ints, floats, text without
# interpolation, true, false, none), `!` and `-`, `* / %`, `+ - ++`, the
# comparisons, `&&` and `||`, `??`, parentheses, an enum's cases without
# values (`Dot`), and the pipe stages `length` and `get` (a list's item, a
# map's value), and calls of the program's functions (see Calls below).
# Ints, floats, bools and text compare as themselves, an optional as its
# value or none, anything else (a struct, a list, an enum) by how Fors
# prints it.

ENOUGH = 1 << 20  # how much of a value a comparison reads


class ExpressionError(Exception):
    """Why an expression couldn't be evaluated: a breakpoint with it as its
    condition stops, saying so."""


class Case:
    """An enum's case without values (`Dot`), which compares by its name."""

    def __init__(self, name):
        self.name = name

    def shown(self):
        return self.name


class Value:
    """A value other than an int, a float, a bool, text or none."""

    def __init__(self, valobj):
        self.valobj = valobj

    def shown(self):
        valobj = self.valobj.GetNonSyntheticValue()
        descriptor = _descriptor(valobj.GetType())
        shown = descriptor and _show(valobj, descriptor, valobj.GetLoadAddress(), ENOUGH)
        if shown is None:
            raise ExpressionError(f"can't read {self.valobj.GetName()}")
        return shown


# How many times each breakpoint's condition held, by the key its callback
# was given.
_hits = {}

HIT_CONDITION = re.compile(r"^\s*(==|>=|>|<=|<|%)?\s*([0-9]+)\s*$")


def stop_when(frame, bp_loc, extra_args, _internal_dict):
    """A breakpoint's callback, with any of: its condition, its hit condition
    (the condition's hits counted under `key`) and its log message, printed
    instead of stopping. They come hex-coded, so the command setting them
    needs no quoting.

    A hit condition is a number, from which hit on it stops (as lldb-dap's
    is), or one with ==, >=, >, <=, < or % (every so many hits).

    Each is an x and its UTF-8 bytes in hex: lldb would read hex of only
    digits as a number."""
    return _evaluated(lambda: _stop_when(frame, bp_loc, extra_args))


def _stop_when(frame, bp_loc, extra_args):
    condition = _extra(extra_args, "condition")
    hits = _extra(extra_args, "hits")
    message = _extra(extra_args, "log")
    try:
        if condition is not None and not _truth(evaluate(frame, condition)):
            return False
        if hits is not None:
            key = _extra(extra_args, "key")
            _hits[key] = count = _hits.get(key, 0) + 1
            if not _hit(hits, count):
                return False
        if message is not None:
            print(_interpolate(frame, message), flush=True)
            return False
        return True
    except ExpressionError as error:
        location = f"{bp_loc.GetAddress().GetLineEntry().GetFileSpec().GetFilename()}:" \
                   f"{bp_loc.GetAddress().GetLineEntry().GetLine()}"
        print(f"stopped at the breakpoint at {location}: {error}", flush=True)
        return True


def _hit(condition, count):
    found = HIT_CONDITION.match(condition)
    if not found:
        raise ExpressionError(f"the hit condition '{condition}' isn't a number, or one after ==, >=, >, <=, < or %")
    op, number = found.group(1) or ">=", int(found.group(2))
    if op == "%":
        return number > 0 and count % number == 0
    return {"==": count == number, ">=": count >= number, ">": count > number,
            "<=": count <= number, "<": count < number}[op]


def _extra(extra_args, key):
    value = extra_args.GetValueForKey(key)
    if not value.IsValid():
        return None
    text = value.GetStringValue(1 << 16)
    return bytes.fromhex(text[1:]).decode("utf-8")


def _truth(value):
    if not isinstance(value, bool):
        raise ExpressionError(f"{_format(value)} isn't true or false")
    return value


def _interpolate(frame, message):
    """A log message with each {expression} in it as Fors shows it."""
    out = []
    i = 0
    while i < len(message):
        if message.startswith("{{", i) or message.startswith("}}", i):
            out.append(message[i])
            i += 2
        elif message[i] == "{":
            end = message.find("}", i)
            if end < 0:
                raise ExpressionError("a { in the log message isn't closed")
            out.append(_format(evaluate(frame, message[i + 1:end])))
            i = end + 1
        else:
            out.append(message[i])
            i += 1
    return "".join(out)


def _format(value):
    """A value as Fors interpolates it into text."""
    if value is None:
        return "none"
    if isinstance(value, bool):
        return "true" if value else "false"
    if isinstance(value, float):
        # as Fors prints it: 1e21 and 1e-7, where Python writes 1e+21, 1e-07
        return re.sub(r"e([+-])0*(\d)", lambda m: "e" + ("-" if m.group(1) == "-" else "") + m.group(2), repr(value))
    if isinstance(value, (Value, Case)):
        return value.shown()
    return str(value)


TOKEN = re.compile(r"""
    \s*(?:
      (?P<float>[0-9]+(?:\.[0-9]+)?[eE][+-]?[0-9]+|[0-9]+\.[0-9]+)
    | (?P<int>[0-9]+)
    | (?P<text>"(?:[^"\\]|\\.)*")
    | (?P<name>[A-Za-z_][A-Za-z0-9_]*)
    | (?P<op>>>|\?\?|==|!=|<=|>=|&&|\|\||\+\+|[-+*/%<>!().,])
    )""", re.VERBOSE)

ESCAPES = {"n": "\n", "t": "\t", "r": "\r", "0": "\0", '"': '"', "\\": "\\", "{": "{", "}": "}"}


def _tokens(source):
    tokens = []
    at = 0
    source = source.rstrip()
    while at < len(source):
        # after a `.`, a number is a tuple's element, never a float (`p.0.1`)
        if tokens and tokens[-1] == ("op", "."):
            digits = re.match(r"\s*([0-9]+)", source[at:])
            if digits:
                tokens.append(("int", int(digits.group(1))))
                at += digits.end()
                continue
        match = TOKEN.match(source, at)
        if not match or match.end() == at:
            raise ExpressionError(f"can't read the expression at '{source[at:].strip()}'")
        at = match.end()
        kind = match.lastgroup
        text = match.group(kind)
        if kind == "float":
            tokens.append(("value", float(text)))
        elif kind == "int":
            tokens.append(("value", int(text)))
        elif kind == "text":
            tokens.append(("value", _unescape(text[1:-1])))
        elif kind == "name" and text in ("true", "false", "none"):
            tokens.append(("value", {"true": True, "false": False, "none": None}[text]))
        else:
            tokens.append((kind, text))
    return tokens


def _unescape(text):
    out = []
    i = 0
    while i < len(text):
        if text[i] == "{":
            raise ExpressionError("text with {interpolation} isn't supported here")
        if text[i] == "\\" and i + 1 < len(text):
            if text[i + 1] not in ESCAPES:
                raise ExpressionError(f"'\\{text[i + 1]}' isn't an escape")
            out.append(ESCAPES[text[i + 1]])
            i += 2
        else:
            out.append(text[i])
            i += 1
    return "".join(out)


def fors_command(debugger, command, exe_ctx, result, _internal_dict):
    """`fors <expression>`: the expression's value in the selected frame, as
    Fors shows it (text in quotes, as in a list). The VS Code extension
    sends `fors -x <hex>` for a watch or a hover, and `fors -r <hex>` for
    the debug console's input, which runs as lldb's command when it starts
    with one (`bt`, `frame variable`) rather than with a variable's name."""
    command = command.strip()
    console = command.startswith("-r ")
    if command.startswith(("-x ", "-r ")):
        try:
            command = bytes.fromhex(command[3:].strip()).decode("utf-8")
        except ValueError:
            result.SetError("the expression isn't hex-coded")
            return
    frame = exe_ctx.GetFrame()
    if console and _is_command(debugger, frame, command):
        debugger.GetCommandInterpreter().HandleCommand(command, exe_ctx, result)
        return
    if not frame.IsValid():
        result.SetError("the program isn't paused")
        return
    def show():
        value = evaluate(frame, command)
        return _quoted(value) if isinstance(value, str) else _format(value)

    try:
        shown_value = _evaluated(show)
    except ExpressionError as error:
        result.SetError(str(error))
        return
    result.AppendMessage(shown_value)
    result.SetStatus(lldb.eReturnStatusSuccessFinishResult)


def _is_command(debugger, frame, text):
    """Whether the debug console's input is lldb's command: it starts with
    one, and not with a variable's name (`p`, `x` and `c` are commands too)."""
    word = re.match(r"\s*([A-Za-z_][A-Za-z0-9_-]*)", text)
    if not word:
        return False
    name = word.group(1)
    if frame.IsValid() and (frame.FindVariable(name).IsValid()
                            or frame.GetThread().GetProcess().GetTarget().FindFirstGlobalVariable(name).IsValid()):
        return False
    interpreter = debugger.GetCommandInterpreter()
    return interpreter.CommandExists(name) or interpreter.AliasExists(name) or interpreter.UserCommandExists(name)


def shown(frame, source):
    """A Fors expression's value as Fors shows it, or why it has none."""
    try:
        return _evaluated(lambda: _format(evaluate(frame, source)))
    except ExpressionError as error:
        return str(error)


def evaluate(frame, source):
    """A Fors expression's value in the frame: an int, a float, a bool, a
    str, None, a Case or a Value."""
    parser = _Parser(_tokens(source))
    node = parser.expression()
    if parser.at < len(parser.tokens):
        raise ExpressionError(f"can't read the expression at '{parser.tokens[parser.at][1]}'")
    return _evaluate(frame, node)[0]


class _Parser:
    """Parses with Fors's precedence: || below &&, below one comparison,
    below the pipe and ??, below + - ++, below * / %, below ! and unary -,
    below fields. A node is a tuple: ("value", v), ("name", n),
    ("field", node, name), ("unary", op, node), ("binary", op, left, right),
    ("length", node) or ("get", node, key)."""

    def __init__(self, tokens):
        self.tokens = tokens
        self.at = 0

    def peek(self, *ops):
        if self.at < len(self.tokens) and self.tokens[self.at][0] in ("op", "name") \
                and self.tokens[self.at][1] in ops:
            return self.tokens[self.at][1]
        return None

    def take(self, *ops):
        found = self.peek(*ops)
        if found:
            self.at += 1
        return found

    def expression(self):
        return self.binary(self.conjunction, "||")

    def conjunction(self):
        return self.binary(self.comparison, "&&")

    def binary(self, operand, *ops):
        left = operand()
        while True:
            op = self.take(*ops)
            if not op:
                return left
            left = ("binary", op, left, operand())

    def comparison(self):
        left = self.pipe()
        op = self.take("==", "!=", "<", ">", "<=", ">=")
        if not op:
            return left
        right = self.pipe()
        if self.peek("==", "!=", "<", ">", "<=", ">="):
            raise ExpressionError("comparisons don't chain: use && between them")
        return ("binary", op, left, right)

    def pipe(self):
        node = self.additive()
        while True:
            if self.take("??"):
                node = ("binary", "??", node, self.additive())
            elif self.take(">>"):
                stage = self.tokens[self.at] if self.at < len(self.tokens) else None
                if stage is None or stage[0] != "name":
                    raise ExpressionError("a function's name goes after >>")
                if stage[1] == "length":
                    self.at += 1
                    node = ("length", node)
                    continue
                if stage[1] == "get":
                    self.at += 1
                    if not self.take("("):
                        raise ExpressionError("get takes an index or a key: get(1)")
                    key = self.expression()
                    if not self.take(")"):
                        raise ExpressionError("a ( isn't closed")
                    node = ("get", node, key)
                    continue
                # `a >> f(b)` is f(a, b), and `a >> f` f(a)
                name = self.path()
                arguments = self.arguments() if self.peek("(") else []
                node = ("call", name, [node] + arguments)
            else:
                return node

    def additive(self):
        return self.binary(self.multiplicative, "+", "-", "++")

    def multiplicative(self):
        return self.binary(self.unary, "*", "/", "%")

    def unary(self):
        op = self.take("!", "-")
        if op:
            return ("unary", op, self.unary())
        return self.postfix()

    def postfix(self):
        node = self.primary()
        while True:
            if self.take("."):
                if self.at >= len(self.tokens) or self.tokens[self.at][0] not in ("name", "int"):
                    raise ExpressionError("a field's name goes after the .")
                node = ("field", node, str(self.tokens[self.at][1]))
                self.at += 1
            elif self.peek("(") and _path_of(node) is not None:
                # a function's name, with its module (`std.lists.sum`)
                node = ("call", _path_of(node), self.arguments())
            else:
                return node

    def path(self):
        """A function's name, with its module: `sum`, `lists.sum`."""
        parts = []
        while True:
            if self.at >= len(self.tokens) or self.tokens[self.at][0] != "name":
                raise ExpressionError("a function's name goes after >>")
            parts.append(self.tokens[self.at][1])
            self.at += 1
            if not self.take("."):
                return ".".join(parts)

    def arguments(self):
        """A call's arguments, in parentheses."""
        self.take("(")
        arguments = []
        if self.take(")"):
            return arguments
        while True:
            arguments.append(self.expression())
            if self.take(")"):
                return arguments
            if not self.take(","):
                raise ExpressionError("a call's arguments are split by commas, and end with )")

    def primary(self):
        if self.at >= len(self.tokens):
            raise ExpressionError("the expression ends too soon")
        kind, text = self.tokens[self.at]
        self.at += 1
        if kind in ("value", "name"):
            return (kind, text)
        if (kind, text) == ("op", "("):
            node = self.expression()
            if not self.take(")"):
                raise ExpressionError("a ( isn't closed")
            return node
        raise ExpressionError(f"can't read the expression at '{text}'")


def _path_of(node):
    """A name or a field of a name, as written (`std.lists.sum`), or None."""
    if node[0] == "name":
        return node[1]
    if node[0] == "field" and not node[2].isdigit():
        inner = _path_of(node[1])
        return inner and f"{inner}.{node[2]}"
    return None


def _evaluate(frame, node):
    """A node's value, and the variable it was read from (for its fields), or
    None. && and || read their right side only when it decides, as in Fors."""
    kind = node[0]
    if kind == "value":
        return node[1], None
    if kind == "name":
        valobj = _variable(frame, node[1])
        return (Case(node[1]), None) if valobj is None else (_python(valobj), valobj)
    if kind == "field":
        _, valobj = _evaluate(frame, node[1])
        child = _field(valobj, node[2], _written(node[1]))
        return _python(child), child
    if kind == "call":
        return _call_function(frame, node[1], [_evaluate(frame, argument) for argument in node[2]])
    if kind == "length":
        return _length(_evaluate(frame, node[1])[0]), None
    if kind == "get":
        child = _get(_evaluate(frame, node[1])[0], _evaluate(frame, node[2])[0])
        return (None, None) if child is None else (_python(child), child)
    if kind == "unary":
        value = _evaluate(frame, node[2])[0]
        if node[1] == "!":
            return not _truth(value), None
        if not _number(value):
            raise ExpressionError(f"- needs a number, not {_format(value)}")
        return -value, None

    op, left_node, right_node = node[1], node[2], node[3]
    left = _evaluate(frame, left_node)[0]
    if op == "&&":
        return _truth(left) and _truth(_evaluate(frame, right_node)[0]), None
    if op == "||":
        return _truth(left) or _truth(_evaluate(frame, right_node)[0]), None
    if op == "??":
        return (_evaluate(frame, right_node)[0] if left is None else left), None
    right = _evaluate(frame, right_node)[0]
    if op in ("==", "!=", "<", ">", "<=", ">="):
        return _compare(op, left, right), None
    return _arithmetic(op, left, right), None


# Calls. A debug build has, for each of its functions, an entry a debugger
# calls it through (see the compiler's LlvmEmitter.DebugEntries):
# `<symbol>.debug(args, result)` takes an array of pointers to the
# arguments' slots, takes its own references to them, and stores what the
# function gives in the result's slot; `<symbol>.debug.release(result)`
# gives that up, once the expression has been shown.

# What to undo when the expression is done: the results to release, the
# memory to give back.
_cleanups = None

# lldb's error for an expression that gives no value (UserExpression's
# kNoResult), which a call through an entry is.
NO_RESULT = 0x1001

# How long a call may run before it is stopped and undone.
CALL_TIMEOUT = 3_000_000


def _evaluated(work):
    """Runs work (which evaluates an expression and shows what it needs to),
    then releases what its calls gave and gives back their memory."""
    global _cleanups
    saved, _cleanups = _cleanups, []
    try:
        return work()
    finally:
        cleanups, _cleanups = _cleanups, saved
        for cleanup in reversed(cleanups):
            try:
                cleanup()
            except Exception:  # noqa: BLE001 - undoing goes on with the rest
                pass


def _cleanup(undo):
    """Undoes something when the expression is done (outside _evaluated, as
    when a test evaluates directly, it is left)."""
    if _cleanups is not None:
        _cleanups.append(undo)


def _functions(target, name):
    """The program's functions by the name, tried with std. before it and,
    for a module's function, by its own name: the copies of a generic one."""
    tried = [name, f"std.{name}"]
    if "." in name:
        tried.append(name.rsplit(".", 1)[1])
    for candidate in tried:
        found = target.FindFunctions(candidate)
        functions = [found.GetContextAtIndex(i).GetFunction() for i in range(found.GetSize())]
        functions = [f for f in functions if f.IsValid() and f.GetName() == candidate]
        if functions:
            return functions
    return []


def _type_of(value, valobj):
    """The Fors type of an argument, or None for none (any optional fits)."""
    if valobj is not None:
        return valobj.GetNonSyntheticValue().GetTypeName()
    if value is None:
        return None
    if isinstance(value, bool):
        return "bool"
    if isinstance(value, int):
        return "int"
    if isinstance(value, float):
        return "float"
    if isinstance(value, str):
        return "string"
    if isinstance(value, Value):
        return value.valobj.GetNonSyntheticValue().GetTypeName()
    return "?"


def _fits(parameter, argument):
    if argument is None:
        return parameter.GetName().endswith("?")
    name = parameter.GetName()
    # a value held by a pointer is its optional's value too
    return name == argument or name == f"{argument}?" and parameter.GetCanonicalType().GetName() == "fors.pointer"


def _call_function(frame, name, arguments):
    target = frame.GetThread().GetProcess().GetTarget()
    functions = _functions(target, name)
    if not functions:
        raise ExpressionError(f"there's no function {name} in the program (only the functions it calls are)")
    types = [_type_of(value, valobj) for value, valobj in arguments]
    fitting = []
    for function in functions:
        parameters = function.GetType().GetFunctionArgumentTypes()
        if parameters.GetSize() == len(arguments) and all(
                _fits(parameters.GetTypeAtIndex(i), types[i]) for i in range(len(arguments))):
            fitting.append(function)
    if not fitting:
        given = ", ".join(t or "none" for t in types)
        copies = "; ".join(
            "(" + ", ".join(f.GetType().GetFunctionArgumentTypes().GetTypeAtIndex(i).GetName()
                            for i in range(f.GetType().GetFunctionArgumentTypes().GetSize())) + ")"
            for f in functions)
        raise ExpressionError(f"{name} isn't called with ({given}) in the program, only with {copies}")
    function = fitting[0]
    symbol = target.ResolveLoadAddress(function.GetStartAddress().GetLoadAddress(target)).GetSymbol().GetName()
    entry = _address(target, f"{symbol}.debug")
    release = _address(target, f"{symbol}.debug.release")
    if entry is None or release is None:
        raise ExpressionError(f"{name} can't be called here: build the program again (fors build)")

    process = target.GetProcess()
    parameters = function.GetType().GetFunctionArgumentTypes()
    slots = [_slot(process, value, valobj, parameters.GetTypeAtIndex(i))
             for i, (value, valobj) in enumerate(arguments)]
    args = _allocate(process, 8 * max(len(slots), 1))
    _write(process, args, b"".join(slot.to_bytes(8, "little") for slot in slots))
    returns = function.GetType().GetFunctionReturnType()
    gives = returns.IsValid() and returns.GetName() != "void"
    result = _allocate(process, max(returns.GetByteSize() if gives else 0, 8))
    _invoke(frame, entry, args, result)
    if not gives:
        return None, None
    _cleanup(lambda: _invoke(frame, release, args, result))
    valobj = target.CreateValueFromAddress(name, lldb.SBAddress(result, target), returns)
    return _python(valobj), valobj


def _allocate(process, size):
    """Zeroed memory in the program, given back when the expression is done."""
    error = lldb.SBError()
    address = process.AllocateMemory(size, lldb.ePermissionsReadable | lldb.ePermissionsWritable, error)
    if error.Fail():
        raise ExpressionError(f"can't make room for a call's values: {error.GetCString()}")
    _write(process, address, bytes(size))
    _cleanup(lambda: process.DeallocateMemory(address))
    return address


def _write(process, address, data):
    error = lldb.SBError()
    process.WriteMemory(address, data, error)
    if error.Fail():
        raise ExpressionError(f"can't write a call's values: {error.GetCString()}")


def _slot(process, value, valobj, parameter):
    """Where an argument is: its variable's (or field's, or result's) slot,
    or one written for it."""
    if valobj is not None and valobj.GetLoadAddress() != lldb.LLDB_INVALID_ADDRESS:
        return valobj.GetLoadAddress()
    slot = _allocate(process, max(parameter.GetByteSize(), 8))
    if value is None:
        return slot
    if isinstance(value, bool):
        _write(process, slot, bytes([1 if value else 0]))
    elif isinstance(value, int):
        _write(process, slot, value.to_bytes(8, "little", signed=True))
    elif isinstance(value, float):
        _write(process, slot, struct.pack("<d", value))
    elif isinstance(value, str):
        _write(process, slot, _text(process, value).to_bytes(8, "little"))
    else:
        raise ExpressionError(f"{_format(value)} can't be given to a call here: give it a name in the program")
    return slot


def _text(process, value):
    """A text block for the value, a constant (its count -1, so the program
    never frees it, and it is never given back: the program may keep it)."""
    data = value.encode("utf-8")
    error = lldb.SBError()
    block = process.AllocateMemory(16 + len(data) + 1, lldb.ePermissionsReadable | lldb.ePermissionsWritable, error)
    if error.Fail():
        raise ExpressionError(f"can't make room for text: {error.GetCString()}")
    _write(process, block, (-1).to_bytes(8, "little", signed=True) + len(data).to_bytes(8, "little") + data + b"\0")
    return block


def _invoke(frame, entry, args, result):
    """Runs a function's entry in the paused program, through the runtime's
    fors_debug_call, with the program's breakpoints ignored. A runtime error
    or an exit in it aborts the call, and lldb undoes a call that aborts,
    crashes or runs too long, leaving the program as it was paused."""
    target = frame.GetThread().GetProcess().GetTarget()
    call = _address(target, "fors_debug_call")
    if call is None:
        raise ExpressionError("calls need the runtime's fors_debug_call: build the program again (fors build)")
    options = lldb.SBExpressionOptions()
    options.SetLanguage(lldb.eLanguageTypeC)
    options.SetUnwindOnError(True)
    options.SetIgnoreBreakpoints(True)
    options.SetStopOthers(True)
    options.SetTryAllThreads(False)
    options.SetTimeoutInMicroSeconds(CALL_TIMEOUT)
    started = time.monotonic()
    value = frame.EvaluateExpression(
        f"((void (*)(void *, void *, void *)){call:#x})((void *){entry:#x}, (void *){args:#x}, (void *){result:#x})",
        options)
    error = value.GetError()
    # a call of void gives no value, which lldb says as an error of its own
    if error.Success() or error.GetError() == NO_RESULT:
        return
    reason = _call_end(frame)
    if reason:
        raise ExpressionError(f"the call stopped: {reason}")
    # lldb halts a call that runs too long, and says so in several ways
    if time.monotonic() - started >= CALL_TIMEOUT / 1_000_000:
        raise ExpressionError(f"the call ran longer than {CALL_TIMEOUT // 1_000_000} s and was stopped")
    raise ExpressionError(f"the call didn't finish: {(error.GetCString() or '').strip()}")


def _call_end(frame):
    """Why the runtime ended the last call, or None; the thread is out of
    the call after it."""
    target = frame.GetThread().GetProcess().GetTarget()
    end = _address(target, "fors_debug_call_end")
    if end is None:
        return None
    options = lldb.SBExpressionOptions()
    options.SetLanguage(lldb.eLanguageTypeC)
    options.SetUnwindOnError(True)
    options.SetIgnoreBreakpoints(True)
    options.SetTimeoutInMicroSeconds(500_000)
    reason = frame.EvaluateExpression(f"((const char *(*)(void)){end:#x})()", options)
    pointer = reason.GetValueAsUnsigned(0) if reason.GetError().Success() else 0
    if not pointer:
        return None
    error = lldb.SBError()
    text = frame.GetThread().GetProcess().ReadCStringFromMemory(pointer, 4096, error)
    return text if error.Success() else None


def _variable(frame, name):
    valobj = frame.FindVariable(name)
    if not valobj.IsValid():
        valobj = frame.GetThread().GetProcess().GetTarget().FindFirstGlobalVariable(name)
    if not valobj.IsValid():
        if name[0].isupper():
            # an enum's case
            return None
        raise ExpressionError(f"there's no {name} here")
    return valobj


def _written(node):
    """A variable's or a field's name as written (`health.points`)."""
    if node[0] == "name":
        return node[1]
    if node[0] == "field":
        return f"{_written(node[1])}.{node[2]}"
    return "the value"


def _field(valobj, name, written):
    if valobj is None:
        raise ExpressionError(f"only a variable's fields can be read: .{name}")
    children = Children(valobj.GetNonSyntheticValue(), None)
    children.update()
    index = children.get_child_index(name) if children.count else -1
    child = children.get_child_at_index(index) if index >= 0 else None
    if child is None or not child.IsValid():
        if children.count and children.kind in ("list", "set", "map") and name.isdigit():
            raise ExpressionError(f"{written} has no {name}: read a list's item with get")
        raise ExpressionError(f"{written} has no {name}")
    return child


def _python(valobj):
    """A variable's value: an int, a float, a bool or a str as itself, an
    optional as its value or None, anything else as a Value."""
    valobj = valobj.GetNonSyntheticValue()
    name = valobj.GetTypeName()
    process = valobj.GetTarget().GetProcess()
    slot = valobj.GetLoadAddress()
    if name == "int":
        return valobj.GetValueAsSigned()
    if name == "float":
        return float(valobj.GetValue())
    if name == "bool":
        return valobj.GetValueAsUnsigned() != 0
    if slot == lldb.LLDB_INVALID_ADDRESS:
        raise ExpressionError(f"can't read {valobj.GetName()}")
    if name.endswith("?"):
        descriptor = _descriptor(valobj.GetType())
        found = descriptor and _shape(valobj.GetTarget(), descriptor)
        if not found:
            raise ExpressionError(f"can't read {valobj.GetName()}")
        member, offset, sbtype = _members(found[1])[0]
        if _held(valobj) and not _read(process, slot, 8) or not _held(valobj) and not _read(process, slot, 1):
            return None
        return _python(valobj.CreateValueFromAddress(valobj.GetName(), slot + offset, sbtype))
    if _held(valobj) and not _read(process, slot, 8):
        raise ExpressionError(f"{valobj.GetName()} was passed on at its last use, so it's empty here")
    if name == "string":
        block = _read(process, slot, 8)
        length = _read(process, block + 8, 8)
        error = lldb.SBError()
        data = process.ReadMemory(block + 16, length, error) if length else b""
        if error.Fail():
            raise ExpressionError(f"can't read {valobj.GetName()}")
        return data.decode("utf-8", errors="replace")
    return Value(valobj)


def _get(value, key):
    """A list's item at the index, or a map's value for the key (as `get`
    gives them), or None."""
    valobj = value.valobj.GetNonSyntheticValue() if isinstance(value, Value) else None
    descriptor = valobj and _descriptor(valobj.GetType())
    found = descriptor and _shape(valobj.GetTarget(), descriptor)
    if not found or found[0] not in ("list", "map"):
        raise ExpressionError(f"get reads a list's item or a map's value, not {_format(value)}'s")
    children = Children(valobj, None)
    children.update()
    if found[0] == "list":
        if _kind(key) != "int":
            raise ExpressionError(f"a list's index is an int, not {_format(key)}")
        length = _read(valobj.GetTarget().GetProcess(), children.base + LENGTH_OFFSET, 8) or 0
        return children._child(key) if 0 <= key < length else None
    # a map's values are named by their keys as Fors shows them
    shown = _quoted(key) if isinstance(key, str) else _format(key)
    index = children.get_child_index(f"[{shown}]")
    return children.get_child_at_index(index) if index >= 0 else None


def _quoted(text):
    """Text as Fors shows it in a collection."""
    escaped = text.replace("\\", "\\\\").replace('"', '\\"').replace("\n", "\\n").replace("\t", "\\t") \
        .replace("\r", "\\r")
    return f'"{escaped}"'


def _length(value):
    if isinstance(value, str):
        return len(value)
    if isinstance(value, Value):
        valobj = value.valobj.GetNonSyntheticValue()
        descriptor = _descriptor(valobj.GetType())
        found = descriptor and _shape(valobj.GetTarget(), descriptor)
        if found and found[0] in ("list", "set", "map"):
            process = valobj.GetTarget().GetProcess()
            return _read(process, _read(process, valobj.GetLoadAddress(), 8) + LENGTH_OFFSET, 8)
    raise ExpressionError(f"length needs text, a list, a set or a map, not {_format(value)}")


def _number(value):
    return isinstance(value, (int, float)) and not isinstance(value, bool)


def _kind(value):
    """A value's type, as far as a condition tells them apart."""
    if value is None:
        return "none"
    if isinstance(value, bool):
        return "bool"
    if isinstance(value, int):
        return "int"
    if isinstance(value, float):
        return "float"
    if isinstance(value, str):
        return "string"
    return "value"


def _compare(op, left, right):
    if op in ("==", "!=") and (left is None or right is None):
        # an optional against none
        same = left is None and right is None
    elif _kind(left) != _kind(right):
        raise ExpressionError(f"{op} compares values of one type, not {_format(left)} and {_format(right)}")
    elif op in ("==", "!="):
        same = _format(left) == _format(right) if _kind(left) == "value" else left == right
    elif _kind(left) in ("int", "float", "string"):
        return {"<": left < right, ">": left > right, "<=": left <= right, ">=": left >= right}[op]
    else:
        raise ExpressionError(f"{op} compares numbers or text, not {_format(left)} and {_format(right)}")
    return same if op == "==" else not same


def _arithmetic(op, left, right):
    if op == "++":
        if isinstance(left, str) and isinstance(right, str):
            return left + right
        raise ExpressionError(f"++ joins text, not {_format(left)} and {_format(right)}")
    if not (_number(left) and _number(right) and _kind(left) == _kind(right)):
        raise ExpressionError(f"{op} needs two ints or two floats, not {_format(left)} and {_format(right)}")
    if op in ("+", "-", "*"):
        result = left + right if op == "+" else left - right if op == "-" else left * right
        if isinstance(result, int) and not -(1 << 63) <= result < (1 << 63):
            raise ExpressionError(f"{_format(left)} {op} {_format(right)} is too large for an int")
        return result
    if isinstance(left, float):
        if right == 0:
            return math.copysign(math.inf, left) * math.copysign(1, right) if left and op == "/" else math.nan
        return left / right if op == "/" else math.fmod(left, right)
    if right == 0:
        raise ExpressionError("dividing by zero")
    # ints divide toward zero, and % takes the left's sign, as in Fors
    quotient = abs(left) // abs(right) * (1 if (left < 0) == (right < 0) else -1)
    return quotient if op == "/" else left - right * quotient
