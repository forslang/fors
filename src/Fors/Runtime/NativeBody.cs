namespace Fors.Runtime;

// The arguments are a view of the VM's stack, valid only during the call.
internal delegate Value NativeBody(NativeContext context, ReadOnlySpan<Value> arguments);
