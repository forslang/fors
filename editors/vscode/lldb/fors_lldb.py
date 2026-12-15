"""Fors values in lldb, as Fors prints them.

A debug build describes each variable whose value isn't an int, a float or
a bool as a typedef named by its Fors type ("Health", "[int]") of a typedef
named by its type's descriptor ("desc.4"), the constant the runtime writes
values of that type with. For a value of such a type, lldb asks this
module for a summary, which has the paused program call the runtime's
fors_debug_show with the descriptor and the value's address and reads the
text it gives back.

Load it with `command script import <path to this file>`; the VS Code
extension does when it starts lldb-dap.
"""

import re

import lldb

# About how many bytes of a value to show: a long list or text is cut.
LIMIT = 400

DESCRIPTOR = re.compile(r"^desc\.[0-9]+$")


def __lldb_init_module(debugger, _internal_dict):
    debugger.HandleCommand(
        'type summary add --category fors --python-function fors_lldb.summary --regex "^desc\\.[0-9]+$"'
    )
    debugger.HandleCommand("type category enable fors")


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


def summary(valobj, _internal_dict):
    target = valobj.GetTarget()
    process = target.GetProcess()
    descriptor = _descriptor(valobj.GetType())
    slot = valobj.GetLoadAddress()
    if descriptor is None or slot == lldb.LLDB_INVALID_ADDRESS or not process.IsValid():
        return None

    # a value held by a pointer is described as a struct named fors.pointer
    held = valobj.GetType().GetCanonicalType()
    error = lldb.SBError()
    if held.GetName() == "fors.pointer" and valobj.GetData().GetAddress(error, 0) == 0:
        # an optional's none; any other value is null before it is given one, or
        # after it was moved out at its last use
        return "none" if valobj.GetTypeName().endswith("?") else "(empty)"

    desc = _address(target, descriptor)
    show = _address(target, "fors_debug_show")
    if desc is None or show is None:
        return None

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
    result = frame.EvaluateExpression(
        f"((const char *(*)(void *, void *, long)){show:#x})((void *){desc:#x}, (void *){slot:#x}, {LIMIT})",
        options,
    )
    if result.GetError().Fail():
        return None

    error = lldb.SBError()
    text = process.ReadCStringFromMemory(result.GetValueAsUnsigned(0), 64 * 1024, error)
    return text if error.Success() else None
