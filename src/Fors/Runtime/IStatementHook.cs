namespace Fors.Runtime;

// What the debugger does at each statement of a program compiled for it
// (see VirtualMachine.StatementHook): scope is the statement's entry in its
// chunk's debug info.
internal interface IStatementHook
{
  void AtStatement(int scope);
}
