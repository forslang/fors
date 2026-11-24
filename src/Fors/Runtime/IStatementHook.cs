namespace Fors.Runtime;

// What the debugger does at each statement of a program compiled for it
// (see VirtualMachine.StatementHook): scope is the statement's entry in its
// chunk's debug info.
internal interface IStatementHook
{
  // `vm` is the VM running the statement: the program's own, or a task's.
  void AtStatement(VirtualMachine vm, int scope);

  // A task's VM has run its work to the end.
  void Ended(VirtualMachine vm)
  {
  }
}
