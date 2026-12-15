"""Fors values in lldb, as Fors prints them, with their parts to expand.

A debug build describes each variable whose value isn't an int, a float or
a bool as a typedef named by its Fors type ("Health", "[int]") of a typedef
named by its type's descriptor ("desc.4"), the constant the runtime writes
values of that type with, of a struct of the value's size without members
("fors.pointer" for a value held by a pointer). For a value of such a type:

- its summary has the paused program call the runtime's fors_debug_show
  with the descriptor and the value's address, and reads the text it gives
  back;
- its children come from the type's shape, a struct named
  "fors.<kind>.desc.N" (see the compiler's LlvmEmitter.DescribeShapes):
  a struct's fields, a tuple's elements, an optional's value's parts, a
  list's or a set's items, a map's values (named by their keys), an enum
  case's values. Each is a Fors value again, shown and expanded the same
  way.

Load it with `command script import <path to this file>`; the VS Code
extension does when it starts lldb-dap. A published fors has it next to
it, in runtime/lldb.
"""

import re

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

DESCRIPTOR = re.compile(r"^desc\.[0-9]+$")
KINDS = ("struct", "tuple", "optional", "list", "set", "map", "enum")


def __lldb_init_module(debugger, _internal_dict):
    debugger.HandleCommand(
        'type summary add --category fors --expand --python-function fors_lldb.summary --regex "^desc\\.[0-9]+$"'
    )
    debugger.HandleCommand(
        'type synthetic add --category fors --python-class fors_lldb.Children --regex "^desc\\.[0-9]+$"'
    )
    debugger.HandleCommand("type category enable fors")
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

    desc = _address(target, descriptor)
    show = _address(target, "fors_debug_show")
    if desc is None or show is None:
        return None

    text = _call(
        valobj,
        f"((const char *(*)(void *, void *, long)){show:#x})((void *){desc:#x}, (void *){slot:#x}, {LIMIT})",
    )
    if text is None:
        return None

    error = lldb.SBError()
    shown = process.ReadCStringFromMemory(text, 64 * 1024, error)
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
