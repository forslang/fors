using System.Globalization;
using System.Text;
using Fors.Checking;
using Fors.Syntax;

namespace Fors.Llvm;

// The native backend: a checked program written as textual LLVM IR, which
// clang compiles and links with the Rust runtime (runtime/). The VM stays the
// reference: a program must print exactly what the VM prints, and fail with
// the same errors. Anything not handled yet is reported as not supported.
//
// Every value has the checker's type (types, for each expression; declared,
// for each name where it is declared), and the type decides how the value is
// held (LlvmEmitter.Types.cs): an int as an i64, a float as a double, a bool
// (and none) as an i1, a tuple as an LLVM struct of its items, an optional
// of a pointer as the pointer (null for none) and any other optional as
// { i1, T }; text, lists, structs and enum values live in blocks of their
// own and are held by a pointer. A block starts with its reference count.
// Text and lists are made by the runtime; a struct is { count, fields }, an
// enum value { count, case, values }, both laid out and released here.
// Where a value of one type goes where another is wanted (an int into an
// int?, a narrowed int? read as an int), it is converted (Coerce).
//
// What depends on a type (retaining, releasing, ==, ordering, writing it as
// text) is written here, once per type, as small functions; a list keeps a
// descriptor of its items (their size and those functions) so the runtime
// can handle items of any type.
//
// Each local is an alloca in its function's entry block, which LLVM's
// mem2reg turns into registers; top-level variables are globals, which
// functions read and write as the VM's do.
//
// Reference counting: an expression gives a reference of its own (a new
// value has the count 1, reading a variable or an item retains, a text
// literal needs nothing). Whatever takes the value gives that reference up:
// a bind hands it to the variable, `=>` releases the variable's old value,
// an item put in a new list is the list's, operators and calls release their
// arguments after using them (a function only borrows its parameters), and a
// value thrown away is released. A variable's value is released when its
// block ends, or when a jump leaves the block, and a top-level variable's
// when the program ends, after which the runtime checks (when
// FORS_CHECK_LEAKS is set) that nothing is left. Not covered: a jump out of
// the middle of an expression (`a ++ { break }`) leaks what was already
// worked out of it.
internal sealed partial class LlvmEmitter(string file, NativeInputs inputs, DiagnosticBag diagnostics)
{
  // What the code is compiled for: a native executable, or WebAssembly,
  // where pointers are 4 bytes and there is no operating system.
  public bool Wasm { get; init; }

  // A pointer's size and alignment, which Layout needs.
  private int PointerSize => Wasm ? 4 : 8;

  private readonly IReadOnlyDictionary<Expression, TypeSymbol> types = inputs.Types;
  private readonly IReadOnlyDictionary<Span, TypeSymbol> declared = inputs.Declared;
  private readonly IReadOnlyDictionary<FunctionDeclaration, FunctionTypeSymbol> signatures = inputs.Signatures;

  // A value: an LLVM operand (a register or a constant) and its type.
  private readonly record struct V(string Ir, TypeSymbol Type)
  {
    public static readonly V Never = new("", TypeSymbol.Never);

    public static readonly V None = new("false", TypeSymbol.None);
  }

  // Owned: the variable holds a reference of its own to its value, which is
  // released when it goes; a parameter only borrows its caller's.
  private sealed record Variable(string Pointer, TypeSymbol Type, bool Owned = true);

  // Library: the standard library's code (see ErrorPosition).
  private sealed record Function(string Symbol, FunctionTypeSymbol Type, bool Library = false);

  // A function being written: its entry block's allocas, its other
  // instructions, the block being written and whether it has ended.
  private sealed class Body
  {
    public readonly StringBuilder Allocas = new();
    public readonly StringBuilder Code = new();
    public string Label = "entry";
    public bool Terminated;

    // The count its temporaries, labels and allocas are numbered by, and
    // the name of the function, which its lambdas' and local functions'
    // names begin with: a function's names don't change with the code
    // before it, so a part of the program that didn't change gives the same
    // IR (see LlvmSplitter).
    public int Next;
    public string Owner = "";

    // The calls in tail position (see MarkTailCalls), and the function's
    // parameter types in LLVM, which a call must share to be a musttail
    // call; null in main and in tests, which have no tail calls.
    public readonly HashSet<CallExpression> TailCalls = new(ReferenceEqualityComparer.Instance);
    public string? Signature;

    // Whether it is the standard library's code, whose runtime errors are
    // reported at the program's call into it, as on the VM.
    public bool Library;

    // An alloca whose address says where the function's frame is, made
    // when a call first checks the stack (see CheckStack).
    public string? StackMarker;

    // In a program that uses std.panics.recover (see Recovering): whether
    // calls here are followed by a check of the failing flag (not in main
    // or a test, which no recover is ever around), whether one was, and so
    // the function has its unwind block, the variables that block releases
    // and what the function returns.
    public bool Checks;
    public bool Unwinds;
    public readonly List<Variable> Owned = [];
    public string ReturnIr = "void";

    // With debug information (see LlvmEmitter.Debug): the function's
    // subprogram and its file, the place its instructions are written for,
    // and the statement being written.
    public string? Subprogram;
    public string? SubprogramFile;
    public bool LibrarySubprogram;
    public string? Location;
    public Span? Statement;

    // The lexical block of each scope open in the function, made when a
    // variable is first declared in it (the outermost is the subprogram's),
    // and the file it is in.
    public readonly List<(string Node, string File)?> DebugScopes = [];
  }

  // A loop's targets, how many scopes were open around it (so a jump knows
  // which to release), and for a `for` whose list is used, the variable
  // holding the list being built.
  private sealed record Loop(string Continue, string Break, int Scopes, Variable? Buffer);

  private readonly Dictionary<string, Function> _functions = [];

  // The program's own non-generic functions, by their declarations.
  private readonly Dictionary<FunctionDeclaration, Function> _byDeclaration = new(ReferenceEqualityComparer.Instance);

  // The latest binding of each top-level name; functions see the last one,
  // as the VM's do.
  private Dictionary<string, Variable> _globals = [];

  // Each module's top-level values, by its program and their names, and
  // which module each of its functions is; and every top-level value by
  // where its name is declared, for reads from other files.
  private readonly Dictionary<ProgramNode, Dictionary<string, Variable>> _moduleGlobals =
    new(ReferenceEqualityComparer.Instance);

  private readonly Dictionary<FunctionDeclaration, ProgramNode> _moduleOf = new(ReferenceEqualityComparer.Instance);
  private readonly Dictionary<Span, Variable> _valueAt = [];

  // Every top-level variable holding something counted, released when the
  // program ends.
  private readonly List<Variable> _ownedGlobals = [];

  // The globals holding values tasks may read: frozen before the main task
  // starts one (see Tasks).
  private readonly List<Variable> _immutableGlobals = [];

  private readonly StringBuilder _globalDefinitions = new();
  private readonly Dictionary<string, (string Name, int Length)> _strings = [];
  private readonly StringBuilder _stringDefinitions = new();
  private readonly Dictionary<string, string> _texts = [];

  private Body _f = new();
  private List<Dictionary<string, Variable>> _scopes = [];

  // Beside each scope, the variables declared in it whose value to release
  // when it ends (a name bound twice in a scope is two variables).
  private List<List<Variable>> _owned = [];
  private Stack<Loop> _loops = new();

  // The value a pipe stage's `_` (or a `?>>`'s stage) stands for.
  private Stack<Variable> _piped = new();
  private bool _inMain;
  private int _blockDepth;
  private TypeSymbol _returns = TypeSymbol.None;
  private readonly Dictionary<string, int> _globalBinds = [];
  private readonly Dictionary<string, string> _onceGlobals = [];

  // The program as LLVM IR whose main runs its top-level code; with tests,
  // one whose main runs the test it is given the number of instead.
  public string? Emit(ProgramNode program, bool tests = false)
  {
    RejectDeclarations(program);
    _program = program;

    foreach (var function in program.Functions)
    {
      RegisterFunction(function);
    }

    var main = tests ? EmitTestMain(program) : EmitMain(program.Statements);
    var functions = new StringBuilder();
    if (tests)
    {
      for (var i = 0; i < program.Tests.Count; i++)
      {
        functions.Append(EmitTest(program.Tests[i], i));
      }
    }

    foreach (var function in program.Functions)
    {
      if (_functions.TryGetValue(function.Name, out var registered))
      {
        functions.Append(EmitFunction(function, registered));
      }
    }

    EmitInstances(functions);
    // before the helpers are written: describing a type makes its descriptor
    DescribeShapes();

    if (diagnostics.Any())
    {
      return null;
    }

    // before the string constants are written: it makes the files' names
    var files = FileTable();
    // before the type definitions are written: sharing the globals' types
    // can declare types nothing else used, such as an enum case's block
    var freeze = UsesTasks ? FreezeGlobals() : "";
    var output = new StringBuilder();
    // inside a recover a runtime error returns, so the call can't be noreturn
    var header = Header.Replace("{locals}", Locals());
    output.Append(Recovering ? header.Replace(" noreturn\n", "\n") : header);
    output.Append(TextHeader);
    output.Append(SystemHeader);
    output.Append(BinaryHeader);
    output.Append(TasksHeader);
    output.Append(_typeDefinitions);
    output.Append(_stringDefinitions);
    output.Append(_globalDefinitions);
    output.Append(files);
    output.Append('\n');
    output.Append(freeze);
    output.Append(_helpers);
    output.Append(_lambdas);
    output.Append(functions);
    output.Append(main);
    if (DebugInfo)
    {
      output.Append("\ndeclare void @llvm.dbg.declare(metadata, metadata, metadata)\n");
      output.Append(DebugKept());
      output.Append(DebugMetadata());
    }

    var ir = DropUselessPairs(output.ToString());
    // a debug build keeps the frames of calls that can't recurse
    return DebugInfo ? LlvmTailCalls.KeepFrames(ir) : ir;
  }

  // What each task has of its own (natively a task runs on one worker
  // thread at a time, sharing it with others): where the program called
  // into the standard library, its stack's limit and the error flag. In a
  // program that runs tasks they are thread-locals, which the scheduler
  // saves and puts back around each task's turn through the functions
  // below; elsewhere plain globals, read a little faster.
  private string Locals()
  {
    var kind = UsesTasks ? "thread_local global" : "global";
    return $$"""
      @fors.at.line = internal {{kind}} i64 0
      @fors.at.column = internal {{kind}} i64 0
      @fors.at.end_line = internal {{kind}} i64 0
      @fors.at.end_column = internal {{kind}} i64 0
      @fors.at.file = internal {{kind}} i64 0
      @fors_stack_limit = internal {{kind}} i64 0
      @fors_failing = internal {{kind}} i8 0

      define void @fors_locals_save(ptr %buffer) {
        %a = load i64, ptr @fors.at.line
        store i64 %a, ptr %buffer
        %b = load i64, ptr @fors.at.column
        %b.at = getelementptr i64, ptr %buffer, i64 1
        store i64 %b, ptr %b.at
        %c = load i64, ptr @fors.at.end_line
        %c.at = getelementptr i64, ptr %buffer, i64 2
        store i64 %c, ptr %c.at
        %d = load i64, ptr @fors.at.end_column
        %d.at = getelementptr i64, ptr %buffer, i64 3
        store i64 %d, ptr %d.at
        %e = load i64, ptr @fors.at.file
        %e.at = getelementptr i64, ptr %buffer, i64 4
        store i64 %e, ptr %e.at
        %f = load i64, ptr @fors_stack_limit
        %f.at = getelementptr i64, ptr %buffer, i64 5
        store i64 %f, ptr %f.at
        %g = load i8, ptr @fors_failing
        %g.wide = zext i8 %g to i64
        %g.at = getelementptr i64, ptr %buffer, i64 6
        store i64 %g.wide, ptr %g.at
        ret void
      }

      define void @fors_locals_restore(ptr %buffer) {
        %a = load i64, ptr %buffer
        store i64 %a, ptr @fors.at.line
        %b.at = getelementptr i64, ptr %buffer, i64 1
        %b = load i64, ptr %b.at
        store i64 %b, ptr @fors.at.column
        %c.at = getelementptr i64, ptr %buffer, i64 2
        %c = load i64, ptr %c.at
        store i64 %c, ptr @fors.at.end_line
        %d.at = getelementptr i64, ptr %buffer, i64 3
        %d = load i64, ptr %d.at
        store i64 %d, ptr @fors.at.end_column
        %e.at = getelementptr i64, ptr %buffer, i64 4
        %e = load i64, ptr %e.at
        store i64 %e, ptr @fors.at.file
        %f.at = getelementptr i64, ptr %buffer, i64 5
        %f = load i64, ptr %f.at
        store i64 %f, ptr @fors_stack_limit
        %g.at = getelementptr i64, ptr %buffer, i64 6
        %g.wide = load i64, ptr %g.at
        %g = trunc i64 %g.wide to i8
        store i8 %g, ptr @fors_failing
        ret void
      }

      define void @fors_locals_set_failing(i8 %value) {
        store i8 %value, ptr @fors_failing
        ret void
      }

      define i8 @fors_locals_failing() {
        %value = load i8, ptr @fors_failing
        ret i8 %value
      }

      define void @fors_locals_set_stack_limit(i64 %value) {
        store i64 %value, ptr @fors_stack_limit
        ret void
      }
      """;
  }

  // Gives the runtime the function freezing the globals (see Tasks).
  private void SetFreezer()
  {
    if (UsesTasks)
    {
      Emit("call void @fors_set_freezer(ptr @fors.freeze_globals)");
    }
  }

  // What WebAssembly can't do, having no operating system: tasks and
  // channels, sockets and TLS (so std.tasks, std.net and std.http), each
  // reported once, at its first call.
  private ProgramNode? _program;
  private readonly HashSet<string> _refusedOutsideWasm = [];

  // In a WebAssembly build, a call to what needs an operating system (tasks,
  // sockets) is refused where it is compiled, so a module that only could
  // use them (a library holding a server's helpers next to its browser
  // code) costs nothing until the program reaches them. Reported once each,
  // at the program's own `use` of the module when it has one.
  private void RefuseOutsideWasm(string name, CallExpression call)
  {
    var what = name switch
    {
      var n when n.StartsWith("std.system.task_", StringComparison.Ordinal)
                 || n.StartsWith("std.system.channel_", StringComparison.Ordinal) => "tasks and channels (std.tasks)",
      var n when n.StartsWith("std.system.tcp_", StringComparison.Ordinal)
                 || n.StartsWith("std.system.tls_", StringComparison.Ordinal) => "sockets (std.net and std.http)",
      var n when n.StartsWith("std.system.sqlite_", StringComparison.Ordinal) => "SQLite (std.sqlite)",
      var n when n.StartsWith("std.system.crypto_", StringComparison.Ordinal) => "cryptography (std.crypto)",
      _ => null,
    };
    if (what is null || !_refusedOutsideWasm.Add(what))
    {
      return;
    }

    var modules = what.Contains("tasks", StringComparison.Ordinal) ? ["std.tasks"]
      : what.Contains("SQLite", StringComparison.Ordinal) ? ["std.sqlite"]
      : what.Contains("std.crypto", StringComparison.Ordinal) ? ["std.crypto"]
      : new[] { "std.net", "std.http" };
    var place = _program?.Uses.FirstOrDefault(u =>
      modules.Any(m => string.Join('.', u.Path.Select(p => p.Text)).StartsWith(m, StringComparison.Ordinal)))?.Span;
    var one = what.StartsWith("SQLite", StringComparison.Ordinal) || what.StartsWith("crypto", StringComparison.Ordinal);
    diagnostics.Report($"WebAssembly has no {what}: {(one ? "it needs" : "they need")} an operating system",
      place ?? call.Span, hint: $"build without --target wasm to use {(one ? "it" : "them")}");
  }

  private bool? _usesTasks;

  // Whether the program (or a module or standard module it uses) starts
  // tasks. Never in WebAssembly, which refuses them where they are reached.
  private bool UsesTasks => _usesTasks ??= !Wasm && inputs.Natives.Values.Any(native =>
    native.Name is "task_spawn" or "task_scope" && inputs.Modules.GetValueOrDefault(native) == "std.system");

  private const string Header = """
    ; Written by fors build.

    %list = type { i64, i64, i64, ptr }
    %desc = type { i64, ptr, ptr, ptr, ptr, ptr, ptr }

    {locals}

    declare i32 @fors_run_main(ptr, i32, ptr)

    declare void @fors_set_file(ptr, i64)
    declare void @fors_set_files(ptr, i64)
    declare void @fors_fail(ptr, i64, i64, i64, i64, i64, i64) noreturn
    declare void @fors_print_int(i64)
    declare void @fors_print_bool(i1 zeroext)
    declare void @fors_print_text(ptr)
    declare ptr @fors_text_concat(ptr, ptr)
    declare ptr @fors_text_append_owned(ptr, ptr)
    declare zeroext i1 @fors_text_equal(ptr, ptr)
    declare i64 @fors_text_compare(ptr, ptr)
    declare i64 @fors_text_length(ptr)
    declare void @fors_text_retain(ptr)
    declare void @fors_text_release(ptr)
    declare ptr @fors_builder_new()
    declare ptr @fors_builder_limited(i64)
    declare zeroext i1 @fors_builder_full(ptr)
    declare ptr @fors_builder_finish(ptr)
    declare void @fors_write_bytes(ptr, ptr, i64)
    declare void @fors_write_text(ptr, ptr)
    declare void @fors_write_quoted(ptr, ptr)
    declare void @fors_write_int(ptr, i64)
    declare void @fors_write_bool(ptr, i1 zeroext)
    declare void @fors_write_float(ptr, double)
    declare ptr @fors_list_new(ptr, i64)
    declare ptr @fors_list_of_range(ptr, i64, i64)
    declare void @fors_list_retain(ptr)
    declare void @fors_list_release(ptr)
    declare ptr @fors_list_concat(ptr, ptr, ptr)
    declare ptr @fors_list_concat_owned(ptr, ptr, ptr)
    declare ptr @fors_list_push(ptr, ptr, ptr)
    declare ptr @fors_list_push_owned(ptr, ptr, ptr)
    declare ptr @fors_list_slice(ptr, i64, i64, ptr)
    declare ptr @fors_list_slice_owned(ptr, i64, i64, ptr)
    declare void @fors_fail_text(ptr, i64, i64, i64, i64, i64) noreturn
    declare void @fors_recover_enter()
    declare zeroext i1 @fors_recover_leave(ptr, ptr, ptr, ptr)
    declare ptr @fors_list_append(ptr, ptr)
    declare zeroext i1 @fors_list_equal(ptr, ptr)
    declare i64 @fors_list_compare(ptr, ptr)
    declare void @fors_list_write(ptr, ptr)
    declare ptr @fors_tree_new(ptr)
    declare void @fors_tree_retain(ptr)
    declare void @fors_tree_release(ptr)
    declare ptr @fors_tree_find(ptr, ptr, ptr)
    declare ptr @fors_tree_set_owned(ptr, ptr, ptr, i1 zeroext)
    declare ptr @fors_tree_remove_owned(ptr, ptr, ptr)
    declare ptr @fors_tree_first(ptr)
    declare ptr @fors_tree_last(ptr)
    declare ptr @fors_tree_to_list(ptr)
    declare ptr @fors_tree_from_sorted_owned(ptr)
    declare ptr @fors_tree_from_list(ptr, ptr, ptr)
    declare ptr @fors_tree_union(ptr, ptr, ptr)
    declare ptr @fors_tree_filter(ptr, ptr, ptr, i1 zeroext)
    declare zeroext i1 @fors_tree_is_subset(ptr, ptr, ptr)
    declare zeroext i1 @fors_tree_equal(ptr, ptr)
    declare i64 @fors_tree_compare(ptr, ptr)
    declare void @fors_tree_write(ptr, ptr)
    declare ptr @fors_alloc(i64)
    declare void @fors_free(ptr, i64)
    declare void @fors_object_retain(ptr)
    declare zeroext i1 @fors_object_release(ptr)
    declare void @fors_check_leaks()
    declare void @fors_resume(ptr, ptr, i64, i64)
    declare ptr @fors_js_call(ptr, ptr)
    declare i64 @fors_test_index(i32, ptr)
    declare void @fors_test_passed()
    declare void @fors_test_assertion(ptr, ptr)
    declare { i64, i1 } @llvm.sadd.with.overflow.i64(i64, i64)
    declare { i64, i1 } @llvm.ssub.with.overflow.i64(i64, i64)
    declare { i64, i1 } @llvm.smul.with.overflow.i64(i64, i64)


    """;

  private void RejectDeclarations(ProgramNode program)
  {

  }

  private void RegisterFunction(FunctionDeclaration function)
  {
    // every call to a function with a comptime parameter goes to a copy made
    // for what it was given, so the function as written is never compiled
    if (function.TypeParameters.Count == 0 && function.Parameters.Any(p => p.IsComptime))
    {
      return;
    }

    if (function.TypeParameters.Count > 0)
    {
      if (signatures.TryGetValue(function, out var signature))
      {
        _generics[function.Name] = (function, signature);
      }
      else
      {
        Unsupported("this function", function.NameSpan);
      }

      return;
    }

    // a copy made for a comptime parameter's value has the signature the
    // checker gave it, and no name it declared
    if ((declared.TryGetValue(function.NameSpan, out var type) ? type : signatures.GetValueOrDefault(function))
        is not FunctionTypeSymbol functionType)
    {
      Unsupported("this function", function.NameSpan);
      return;
    }

    _functions[function.Name] = new Function($"@fn.{Mangle(function.Name)}", functionType);
    _byDeclaration[function] = _functions[function.Name];
  }

  // The program's top-level code, as `main`: the file's name for errors
  // first, then the statements, then exit code 0.
  private string EmitMain(IReadOnlyList<Statement> statements)
  {
    StartFunction(inMain: true, TypeSymbol.None, "@fors.main");
    StartSubprogram("main", statements is [var first, ..] ? first.Span : new Span(new Position(0, 1, 1), new Position(0, 1, 1)));
    FindMoves([.. inputs.ModulePrograms.SelectMany(m => m.Statements), .. statements]);
    var (name, length) = String(file);
    Emit($"call void @fors_set_file(ptr {name}, i64 {length})");
    SetFiles();
    Emit("call void @fors_set_arguments(i32 %argc, ptr %argv)");
    SetFreezer();
    EmitModuleValues();
    foreach (var statement in statements)
    {
      EmitStatement(statement);
    }

    // a program serving the page goes on after main: its handler may read
    // the globals, so they stay, and nothing is left over yet
    if (!ServesPage)
    {
      foreach (var global in _ownedGlobals)
      {
        ReleaseVariable(global);
      }

      Emit("call void @fors_check_leaks()");
    }
    Terminate("ret i32 0");
    return MainOf($"define internal i32 @fors.main(i32 %argc, ptr %argv){DebugAttachment} {{\nentry:\n{BodyText()}}}\n");
  }

  // The program's body, and the real main, which runs it on a stack of its
  // own (the runtime's fors_run_main).
  private static string MainOf(string body) => body + """

    define i32 @main(i32 %argc, ptr %argv) {
    entry:
      %code = call i32 @fors_run_main(ptr @fors.main, i32 %argc, ptr %argv)
      ret i32 %code
    }

    """;

  // Before a call of the program's functions: a runtime error when the
  // stack is all but used up, as the VM gives when its stack is full,
  // rather than a crash. Where the function's frame is, an alloca's
  // address, is compared with the limit the runtime set.
  private void CheckStack(Span span)
  {
    if (_f.StackMarker is null)
    {
      _f.StackMarker = "%stack.marker";
      _f.Allocas.Append("  %stack.marker = alloca i8\n");
    }

    var here = Temp();
    Emit($"{here} = ptrtoint ptr {_f.StackMarker} to i64");
    var limit = Temp();
    Emit($"{limit} = load i64, ptr @fors_stack_limit");
    var low = Temp();
    Emit($"{low} = icmp ult i64 {here}, {limit}");
    FailIf(low, "stack overflow", span);
  }

  // For `fors test`: a main that sets up the modules' values, as the VM
  // does before a test, and runs the test whose number it is given (with
  // no arguments for the program), never the file's top-level code, then
  // reports that it passed. The top-level code is still written, into a
  // function nothing calls, so the globals the file's functions read exist.
  private string EmitTestMain(ProgramNode program)
  {
    StartFunction(inMain: true, TypeSymbol.None, "@fors.main");
    var (name, length) = String(file);
    Emit($"call void @fors_set_file(ptr {name}, i64 {length})");
    SetFiles();
    Emit("call void @fors_set_arguments(i32 1, ptr %argv)");
    SetFreezer();
    EmitModuleValues();

    var main = SaveState();
    StartFunction(inMain: true, TypeSymbol.None, "@fors.top");
    FindMoves(program.Statements);
    foreach (var statement in program.Statements)
    {
      EmitStatement(statement);
    }

    Terminate("ret void");
    _lambdas.Append($"define internal void @fors.top() {{\nentry:\n{BodyText()}}}\n\n");
    RestoreState(main);

    var which = Temp();
    Emit($"{which} = call i64 @fors_test_index(i32 %argc, ptr %argv)");
    var labels = program.Tests.Select((_, i) => NewLabel($"test.{i}")).ToList();
    var unknown = NewLabel("unknown");
    var done = NewLabel("done");
    Terminate($"switch i64 {which}, label %{unknown} [{string.Concat(labels.Select((l, i) => $" i64 {i}, label %{l}"))} ]");
    for (var i = 0; i < labels.Count; i++)
    {
      StartBlock(labels[i]);
      Emit($"call void @fors.test.{i}()");
      Terminate($"br label %{done}");
    }

    StartBlock(unknown);
    Terminate("ret i32 2");
    StartBlock(done);
    Emit("call void @fors_test_passed()");
    Terminate("ret i32 0");
    return MainOf($"define internal i32 @fors.main(i32 %argc, ptr %argv) {{\nentry:\n{BodyText()}}}\n");
  }

  // A test's body, as a function taking nothing and giving none.
  private string EmitTest(TestDeclaration test, int index)
  {
    StartFunction(inMain: false, TypeSymbol.None, $"@fors.test.{index}");
    StartSubprogram($"test {test.Name}", test.Span);
    FindMoves([test.Body]);
    var value = EmitBlock(test.Body, used: false);
    FinishBody(value, TypeSymbol.None, test.Body.Span);
    return $"define internal void @fors.test.{index}(){DebugAttachment} {{\nentry:\n{BodyText()}}}\n\n";
  }

  // Each module's values, in the order the modules load, into globals its
  // functions see.
  private void EmitModuleValues()
  {
    var programGlobals = _globals;
    foreach (var module in inputs.ModulePrograms)
    {
      _globals = [];
      _moduleGlobals[module] = _globals;
      foreach (var function in module.Functions)
      {
        _moduleOf[function] = module;
      }

      foreach (var statement in module.Statements)
      {
        EmitStatement(statement);
      }
    }

    _globals = programGlobals;
  }

  private string EmitFunction(FunctionDeclaration declaration, Function function)
  {
    var returns = function.Type.ReturnType;
    StartFunction(inMain: false, returns, function.Symbol);
    StartSubprogram(declaration.Name, declaration.Span);
    FindMoves([declaration.Body]);
    var parameters = new List<string>();
    for (var i = 0; i < declaration.Parameters.Count; i++)
    {
      var parameter = declaration.Parameters[i];
      var type = function.Type.Parameters[i];
      var incoming = $"%p.{Mangle(parameter.Name)}";
      parameters.Add($"{Ir(type)} {incoming}");
      var slot = Local(parameter.Name, type, argument: i + 1);
      Emit($"store {Ir(type)} {incoming}, ptr {slot.Pointer}");
    }

    StartBody(function.Type.Parameters.Select(Ir), declaration.Body);
    var value = EmitBlock(declaration.Body, used: !IsVoid(returns));
    FinishBody(value, returns, declaration.Body.Span);
    return $"define internal {ReturnIr(returns)} {function.Symbol}({string.Join(", ", parameters)}){DebugAttachment} {{\n"
           + $"entry:\n{BodyText()}}}\n\n" + DebugEntries(function.Symbol, function.Type);
  }

  // A function's end: its body's value returned, or dropped when it
  // returns none, and its parameters released (a function owns the
  // arguments it is given).
  private void FinishBody(V value, TypeSymbol returns, Span span)
  {
    if (_f.Terminated)
    {
      return;
    }

    // a debugger stops at the body's end before the function returns
    if (_f.Subprogram is not null)
    {
      _f.Location = DebugLocation(span.End);
    }

    if (IsVoid(returns))
    {
      Discard(value);
      ReleaseScopesFrom(0);
      Terminate("ret void");
      return;
    }

    var result = Coerce(value, returns, span);
    if (_f.Terminated)
    {
      Terminate("unreachable");
      return;
    }

    ReleaseScopesFrom(0);
    Terminate($"ret {Ir(returns)} {result.Ir}");
  }

  // Tail calls: a call whose value is the function's own (its body's last
  // expression, through blocks, an if's branches, a match's arms and a
  // then's body, and a return's value) releases the function's values and
  // is the function's last instruction, so deep recursion runs in constant
  // stack as on the VM. A call to a function with the same parameter types
  // is a musttail call, which LLVM always makes one; any other is a tail
  // call, which the backend usually does. A debug build keeps the mark
  // only on calls that can recurse (see LlvmTailCalls).
  private void StartBody(IEnumerable<string> parameterTypes, Expression body)
  {
    _f.Signature = string.Join(", ", parameterTypes);
    _f.Library = IsLibrary(body.Span);
    MarkTailCalls(body);
  }

  // Runtime errors in the standard library's code: the VM reports them at
  // the program's call into it (its spans are hidden), so the program's
  // code keeps where it calls the library in @fors.at.line and .column
  // (and where the call ends, for dbg, in .end_line and .end_column) around
  // each such call (put back after, since the library may call the program
  // back), and the library's code reports that.
  private static bool IsLibrary(Span span) =>
    span.Start.File is { } file && Pipeline.IsStandardLibraryFile(file);

  private static readonly string[] AtGlobals =
    ["@fors.at.line", "@fors.at.column", "@fors.at.end_line", "@fors.at.end_column", "@fors.at.file"];

  // Where a runtime error is: its file's number (see FileNumber), and the
  // line and column it starts and ends at, so the CLI underlines all of it.
  private (string File, string Line, string Column, string EndLine, string EndColumn) ErrorPosition(Span span)
  {
    var (line, column) = PositionOf(span.Start, 0);
    var (endLine, endColumn) = PositionOf(span.End, 2);
    if (!_f.Library)
    {
      return (FileNumber(span.Start).ToString(CultureInfo.InvariantCulture), line, column, endLine, endColumn);
    }

    var number = Temp();
    Emit($"{number} = load i64, ptr {AtGlobals[4]}");
    return (number, line, column, endLine, endColumn);
  }

  // The files runtime errors can be in, by number: the program's own file
  // first, then each module's as its code is written. main gives the
  // runtime their names (fors_set_files), from a table written last.
  private readonly Dictionary<string, int> _fileNumbers = [];

  private int FileNumber(Position position)
  {
    var name = position.File ?? file;
    if (_fileNumbers.Count == 0)
    {
      _fileNumbers[file] = 0;
    }

    if (!_fileNumbers.TryGetValue(name, out var number))
    {
      number = _fileNumbers.Count;
      _fileNumbers[name] = number;
    }

    return number;
  }

  private void SetFiles()
  {
    var count = Temp();
    Emit($"{count} = load i64, ptr @fors.files.count");
    Emit($"call void @fors_set_files(ptr @fors.files, i64 {count})");
  }

  // Each file's name as a pointer and a length, in their numbers' order.
  private string FileTable()
  {
    FileNumber(new Position(0, 1, 1));
    var entries = _fileNumbers.OrderBy(pair => pair.Value).Select(pair =>
    {
      var (name, length) = String(pair.Key);
      return $"{{ ptr, i64 }} {{ ptr {name}, i64 {length} }}";
    }).ToList();
    return $"@fors.files = private constant [{entries.Count} x {{ ptr, i64 }}] [{string.Join(", ", entries)}]\n"
           + $"@fors.files.count = private constant i64 {entries.Count}\n";
  }

  // Where a call ends, as dbg shows it.
  private (string Line, string Column) EndPosition(Span span) => PositionOf(span.End, 2);

  private (string Line, string Column) PositionOf(Position position, int global)
  {
    if (!_f.Library)
    {
      return (position.Line.ToString(CultureInfo.InvariantCulture),
        position.Column.ToString(CultureInfo.InvariantCulture));
    }

    var line = Temp();
    Emit($"{line} = load i64, ptr {AtGlobals[global]}");
    var column = Temp();
    Emit($"{column} = load i64, ptr {AtGlobals[global + 1]}");
    return (line, column);
  }

  // Around a call from the program's code into the library's: where it is
  // called, then what was there before.
  private string[]? EnterLibrary(bool library, Span span)
  {
    if (!library || _f.Library)
    {
      return null;
    }

    var saved = new string[AtGlobals.Length];
    for (var i = 0; i < AtGlobals.Length; i++)
    {
      saved[i] = Temp();
      Emit($"{saved[i]} = load i64, ptr {AtGlobals[i]}");
    }

    long[] place = [span.Start.Line, span.Start.Column, span.End.Line, span.End.Column, FileNumber(span.Start)];
    for (var i = 0; i < AtGlobals.Length; i++)
    {
      Emit($"store i64 {place[i]}, ptr {AtGlobals[i]}");
    }

    return saved;
  }

  private void LeaveLibrary(string[]? saved)
  {
    if (saved is not null && !_f.Terminated)
    {
      for (var i = 0; i < AtGlobals.Length; i++)
      {
        Emit($"store i64 {saved[i]}, ptr {AtGlobals[i]}");
      }
    }
  }

  private void MarkTailCalls(Expression expression)
  {
    switch (expression)
    {
      case BlockExpression { Statements: [.., ExpressionStatement last] }:
        MarkTailCalls(last.Expression);
        break;
      case IfExpression e:
        MarkTailCalls(e.Then);
        if (e.Else is not null)
        {
          MarkTailCalls(e.Else);
        }

        break;
      case ParenthesizedExpression e:
        MarkTailCalls(e.Inner);
        break;
      case MatchExpression e:
        foreach (var arm in e.Arms)
        {
          MarkTailCalls(arm.Body);
        }

        break;
      case ThenExpression e:
        MarkTailCalls(e.Body);
        break;
      case CallExpression e:
        _f.TailCalls.Add(e);
        break;
    }
  }

  // Whether this call, giving `returns`, can be the function's last
  // instruction: it is in tail position and gives what the function does
  // (none for none), so nothing is left to do with its value; and, as on
  // the VM, it isn't traced, which is done with its value.
  private bool IsTailCall(CallExpression e, TypeSymbol returns) =>
    _f.Signature is not null && _f.TailCalls.Contains(e) && returns != TypeSymbol.Never
    && !IsTracedStage(e)
    && (IsVoid(_returns) ? IsVoid(returns) : returns == _returns);

  // The call as the function's last instruction: the function's values are
  // released first (the arguments are the callee's already), then its
  // value returned.
  private V TailCall(string callee, IReadOnlyList<string> parameterTypes, string arguments, TypeSymbol returns)
  {
    ReleaseScopesFrom(0);
    var kind = string.Join(", ", parameterTypes) == _f.Signature ? "musttail " : "tail ";
    if (IsVoid(returns))
    {
      Emit($"{kind}call void {callee}({arguments})");
      Terminate("ret void");
    }
    else
    {
      var value = Temp();
      Emit($"{value} = {kind}call {Ir(returns)} {callee}({arguments})");
      Terminate($"ret {Ir(returns)} {value}");
    }

    return V.Never;
  }

  // A function's start, owner its symbol (see Body.Owner).
  private void StartFunction(bool inMain, TypeSymbol returns, string owner = "")
  {
    _f = new Body { Checks = Recovering && !inMain, ReturnIr = ReturnIr(returns), Owner = owner };
    _scopes.Clear();
    _owned.Clear();
    PushScope();
    _loops.Clear();
    _piped.Clear();
    _inMain = inMain;
    _blockDepth = 0;
    _returns = returns;
  }

  // Statements

  private void EmitStatement(Statement statement)
  {
    var before = EnterStatement(statement);
    EmitStatementAt(statement);
    LeaveStatement(before);
  }

  private void EmitStatementAt(Statement statement)
  {
    switch (statement)
    {
      // its list isn't made, unless the trace shows it
      case ExpressionStatement { Expression: var expression } when Unparenthesized(expression) is ForExpression loop
                                                                   && !Tracing:
        EmitFor(loop, collect: false);
        break;
      case ExpressionStatement s:
        Discard(EmitExpression(s.Expression));
        break;
      case BindStatement s:
        EmitBind(s);
        break;
      case TupleBindStatement s:
      {
        var value = EmitExpression(s.Value);
        if (!IsDead(value))
        {
          BindPattern(value, s.Pattern, s.Mutable, top: _inMain && _blockDepth == 0);
        }

        break;
      }
      case AssignStatement s:
        EmitAssign(s);
        break;
      case TupleAssignStatement s:
      {
        var value = EmitExpression(s.Value);
        if (!IsDead(value))
        {
          AssignPattern(value, s.Targets);
        }

        break;
      }
      case WhileStatement s:
        EmitWhile(s);
        break;
      case LocalFunctionStatement s:
        EmitLocalFunction(s);
        break;
      case BreakStatement s:
        EmitBreak(s);
        break;
      case ContinueStatement:
        if (_loops.TryPeek(out var continueLoop))
        {
          ReleaseScopesFrom(continueLoop.Scopes);
          Terminate($"br label %{continueLoop.Continue}");
        }

        break;
      case ReturnStatement s when !_inMain:
      {
        if (s.Value is not null && _f.Signature is not null)
        {
          MarkTailCalls(s.Value);
        }

        var value = s.Value is null ? V.None : EmitExpression(s.Value);
        if (IsDead(value))
        {
          break;
        }

        if (IsVoid(_returns))
        {
          // a function returning none drops the value, as the VM's does
          Discard(value);
          ReleaseScopesFrom(0);
          Terminate("ret void");
          break;
        }

        var result = Coerce(value, _returns, s.Span);
        ReleaseScopesFrom(0);
        Terminate($"ret {Ir(_returns)} {result.Ir}");
        break;
      }
      default:
        Unsupported(Describe(statement), statement.Span);
        break;
    }
  }

  private void EmitBind(BindStatement s)
  {
    var value = EmitExpression(s.Value);
    if (IsDead(value))
    {
      return;
    }

    var type = Declared(s.NameSpan) ?? value.Type;
    if (HasUnknown(type) && !HasUnknown(value.Type))
    {
      type = value.Type;
    }

    var converted = Coerce(value, type, s.Value.Span);
    if (IsDead(converted))
    {
      return;
    }

    var variable = Declare(s.Name, type, top: _inMain && _blockDepth == 0, s.Mutable);
    Store(variable, converted);
    if (_inMain && _blockDepth == 0)
    {
      _valueAt[s.NameSpan] = variable;
    }
  }

  // A new variable: a global for top-level code outside any block, a local
  // anywhere else.
  private Variable Declare(string name, TypeSymbol type, bool top, bool mutable = false) =>
    top ? Global(name, type, mutable) : Local(name, type);

  private void Store(Variable variable, V value) =>
    Emit($"store {Ir(variable.Type)} {value.Ir}, ptr {variable.Pointer}");

  private void EmitAssign(AssignStatement s)
  {
    if (Lookup(s.Name) is not { } variable)
    {
      Unsupported("this assignment", s.Span);
      return;
    }

    // `xs >> push(x) => xs`: the list taken out of its variable (which
    // holds an empty list for the moment) grows in place when nothing else
    // holds it
    if (s.Fields is null && IsPushOnto(s, variable))
    {
      var call = (CallExpression)Unparenthesized(s.Value);
      // the list before the push, as the trace shows a chain's start
      var stage = EnterTrace(call);
      TraceValue(call.Arguments[0], Load(variable, retain: false));
      var item = EmitExpression(call.Arguments[1]);
      if (IsDead(item))
      {
        return;
      }

      var listType = (ListTypeSymbol)variable.Type;
      var converted = Coerce(item, listType.Element, s.Span);
      var list = Load(variable, retain: false);
      var empty = Temp();
      Emit($"{empty} = call ptr @fors_list_new(ptr {Desc(listType.Element)}, i64 0)");
      Emit($"store ptr {empty}, ptr {variable.Pointer}");
      var slot = Spill(converted);
      var grown = Temp();
      Emit($"{grown} = call ptr @fors_list_push_owned(ptr {list.Ir}, ptr {slot}, ptr {Desc(listType.Element)})");
      Release(converted);
      TraceValue(call, new V(grown, listType), stage);
      AssignVariable(variable, new V(grown, listType), s.Span);
      return;
    }

    var replaced = s.Fields is null ? ReplacedRead(s) : null;
    if (replaced is not null)
    {
      _replaced.Add(replaced);
    }

    var value = EmitExpression(s.Value);
    if (replaced is not null)
    {
      _replaced.Remove(replaced);
    }

    if (IsDead(value))
    {
      return;
    }

    if (s.Fields is { Count: > 0 } fields)
    {
      // `v => p.pos.x`: p becomes a copy with the field changed
      var current = Load(variable);
      value = WithPath(current, [.. fields.Select(f => f.Name)], 0, value, s.Span);
      if (IsDead(value))
      {
        return;
      }
    }

    AssignVariable(variable, value, s.Span);
  }

  private bool IsPushOnto(AssignStatement s, Variable variable) =>
    variable.Type is ListTypeSymbol && Unparenthesized(s.Value) is CallExpression
    {
      Callee: NameExpression { Name: "push" }, Arguments: [NameExpression { Name: var name }, _],
    } call && name == s.Name && inputs.Natives.TryGetValue(call, out var target) && inputs.Modules.ContainsKey(target)
    && inputs.Modules[target] is null && !inputs.Bodies.ContainsKey(target);

  // The new value goes in, then the old one goes.
  private void AssignVariable(Variable variable, V value, Span span)
  {
    var converted = Coerce(value, variable.Type, span);
    if (IsDead(converted))
    {
      return;
    }

    V? old = null;
    if (IsCounted(variable.Type))
    {
      var loaded = Temp();
      Emit($"{loaded} = load {Ir(variable.Type)}, ptr {variable.Pointer}");
      old = new V(loaded, variable.Type);
    }

    Store(variable, converted);
    if (old is { } previous)
    {
      Release(previous);
    }
  }

  private void EmitWhile(WhileStatement loop)
  {
    var condition = NewLabel("while.condition");
    var body = NewLabel("while.body");
    var end = NewLabel("while.end");
    _repeats.Add(_scopes.Count);
    StartBlock(condition);
    var test = EmitExpression(loop.Condition);
    if (IsDead(test))
    {
      _repeats.RemoveAt(_repeats.Count - 1);
      return;
    }

    Terminate($"br i1 {test.Ir}, label %{body}, label %{end}");
    StartBlock(body);
    _loops.Push(new Loop(condition, end, _scopes.Count, null));
    Discard(EmitBlock(loop.Body, used: false));
    _loops.Pop();
    _repeats.RemoveAt(_repeats.Count - 1);
    StartBlock(end, jumpTo: condition);
  }

  private void EmitBreak(BreakStatement s)
  {
    if (!_loops.TryPeek(out var loop))
    {
      return;
    }

    if (s.Value is not null)
    {
      var value = EmitExpression(s.Value);
      if (IsDead(value))
      {
        return;
      }

      if (loop.Buffer is null)
      {
        Discard(value);
      }
      else
      {
        Append(loop.Buffer, value, s.Value.Span);
      }
    }

    ReleaseScopesFrom(loop.Scopes);
    Terminate($"br label %{loop.Break}");
  }

  // Loops

  // `xs >> for x { … }`: as a statement (collect false) no list is made; as
  // a value, each round's body value is added to a list being built (left
  // out when it is none, as the VM does), held in a hidden variable so a
  // return inside releases it.
  private V EmitFor(ForExpression loop, bool collect)
  {
    loop = Checking.ForRewrites.Of(loop);
    PushScope();
    _blockDepth++;
    Variable? buffer = null;
    if (collect)
    {
      if (TypeOf(loop) is not ListTypeSymbol listType)
      {
        _blockDepth--;
        PopScope();
        return Unsupported("this for", loop.Span);
      }

      buffer = Local("for.list", listType);
      var made = Temp();
      Emit($"{made} = call ptr @fors_list_new(ptr {Desc(listType.Element)}, i64 0)");
      Store(buffer, new V(made, listType));
    }

    var iterable = Unparenthesized(loop.Iterable);
    if (iterable is RangeExpression range)
    {
      var start = EmitExpression(range.Start);
      var end = EmitExpression(range.End);
      if (!IsDead(start) && !IsDead(end))
      {
        var last = range.Inclusive ? Checked("sadd", end.Ir, "1", range.Span) : end.Ir;
        if (Tracing)
        {
          // the range the loop counts through, never made otherwise
          var first = Temp();
          Emit($"{first} = insertvalue {{ i64, i64 }} zeroinitializer, i64 {start.Ir}, 0");
          var made = Temp();
          Emit($"{made} = insertvalue {{ i64, i64 }} {first}, i64 {last}, 1");
          TraceValue(loop.Iterable, new V(made, TypeSymbol.Range));
        }

        CountedLoop(loop, start.Ir, last, index => new V(index, TypeSymbol.Int), buffer);
      }
    }
    else
    {
      var value = EmitExpression(loop.Iterable);
      if (!IsDead(value) && value.Type is SetTypeSymbol)
      {
        // a set's items, in order, as a list of its own
        var items = TreeList(value);
        Release(value);
        value = items;
      }

      if (!IsDead(value))
      {
        switch (value.Type)
        {
          case ListTypeSymbol listType:
          {
            var held = Local("for.items", value.Type);
            Store(held, value);
            CountedLoop(loop, "0", LengthOf(value.Ir),
              index => LoadItem(ItemAddress(value.Ir, index, listType.Element), listType.Element), buffer);
            break;
          }
          case var t when t == TypeSymbol.Range:
          {
            var start = Temp();
            Emit($"{start} = extractvalue {{ i64, i64 }} {value.Ir}, 0");
            var end = Temp();
            Emit($"{end} = extractvalue {{ i64, i64 }} {value.Ir}, 1");
            CountedLoop(loop, start, end, index => new V(index, TypeSymbol.Int), buffer);
            break;
          }
          case var t when t == TypeSymbol.Bytes:
          {
            var held = Local("for.bytes", value.Type);
            Store(held, value);
            CountedLoop(loop, "0", BytesLength(value.Ir), index => ByteAt(value.Ir, index), buffer);
            break;
          }
          case StructTypeSymbol seqType when IsSeq(seqType):
            SeqLoop(loop, value, seqType, buffer);
            break;
          default:
            Discard(value);
            Unsupported("a for over this", loop.Iterable.Span);
            break;
        }
      }
    }

    V result = V.None;
    if (buffer is not null && !_f.Terminated)
    {
      // the list is taken out of its hidden variable, which then holds null
      result = Load(buffer, retain: false);
      Emit($"store ptr null, ptr {buffer.Pointer}");
    }

    _blockDepth--;
    PopScope();
    return _f.Terminated ? V.Never : result;
  }

  // std.seqs's Seq: a struct of that name declared in the standard library.
  private static bool IsSeq(StructTypeSymbol type) =>
    type.Name == "Seq" && type.Definition.Declaration.Span.Start.File is { } file
                       && Pipeline.IsStandardLibraryFile(file);

  // A loop counting from start up to end (not included); each round binds
  // the loop's variable (or pattern) to what item gives for the index.
  private void CountedLoop(ForExpression loop, string start, string end, Func<string, V> item, Variable? buffer)
  {
    var counter = Alloca("i64", "for.index");
    Emit($"store i64 {start}, ptr {counter}");
    var condition = NewLabel("for.condition");
    var body = NewLabel("for.body");
    var next = NewLabel("for.next");
    var done = NewLabel("for.end");
    StartBlock(condition);
    var index = Temp();
    Emit($"{index} = load i64, ptr {counter}");
    var more = Temp();
    Emit($"{more} = icmp slt i64 {index}, {end}");
    Terminate($"br i1 {more}, label %{body}, label %{done}");

    StartBlock(body);
    EmitRound(loop, () => item(index), buffer, next, done);

    StartBlock(next);
    var current = Temp();
    Emit($"{current} = load i64, ptr {counter}");
    var following = Temp();
    Emit($"{following} = add nsw i64 {current}, 1");
    Emit($"store i64 {following}, ptr {counter}");
    StartBlock(done, jumpTo: condition);
  }

  // `seq >> for x { … }`: one item read per round, by calling the
  // sequence's pull, until it gives none; what is left to read is held in a
  // hidden variable, so break and return release it with the loop's scope.
  private void SeqLoop(ForExpression loop, V sequence, StructTypeSymbol seqType, Variable? buffer)
  {
    var held = Local("for.seq", seqType);
    Store(held, sequence);
    var condition = NewLabel("for.condition");
    var body = NewLabel("for.body");
    var done = NewLabel("for.end");
    StartBlock(condition);
    var current = Load(held, retain: false);
    var pull = LoadField(current, 0, retain: false);
    var pullType = (FunctionTypeSymbol)pull.Type;
    var address = Temp();
    Emit($"{address} = getelementptr inbounds {ClosureIr}, ptr {pull.Ir}, i32 0, i32 1");
    var code = Temp();
    Emit($"{code} = load ptr, ptr {address}");
    var pulled = new V(Temp(), pullType.ReturnType);
    Emit($"{pulled.Ir} = call {Ir(pullType.ReturnType)} {code}(ptr {pull.Ir})");
    Terminate($"br i1 {IsPresent(pulled)}, label %{body}, label %{done}");

    // the item and the rest, both taken over from the pair pulled; the
    // rest replaces what was held
    StartBlock(body);
    var pair = Unwrap(pulled);
    var item = ExtractItem(pair, 0);
    var rest = ExtractItem(pair, 1);
    Release(current);
    Store(held, rest);
    EmitRound(loop, () => item, buffer, condition, done);
    StartBlock(done, jumpTo: condition);
  }

  // A round of a `for`: the loop's variable (or pattern) bound to the item,
  // the body, and its value added to the list being built.
  private void EmitRound(ForExpression loop, Func<V> item, Variable? buffer, string next, string done)
  {
    _repeats.Add(_scopes.Count);
    _loops.Push(new Loop(next, done, _scopes.Count, buffer));
    PushScope();
    _blockDepth++;
    var value = item();
    if (loop.Pattern is { } pattern)
    {
      BindPattern(value, pattern, mutable: false, top: false);
    }
    else
    {
      var type = Declared(loop.VariableSpan) ?? value.Type;
      Store(Local(loop.Variable, type), Coerce(value, type, loop.VariableSpan));
    }

    var bodyValue = EmitBlock(loop.Body, used: buffer is not null);
    if (buffer is null)
    {
      Discard(bodyValue);
    }
    else if (!IsDead(bodyValue))
    {
      Append(buffer, bodyValue, loop.Body.Span);
    }

    _blockDepth--;
    PopScope();
    _loops.Pop();
    _repeats.RemoveAt(_repeats.Count - 1);
  }

  // Adds a round's value to the list a `for` builds: nothing for none, an
  // optional's value when it has one, anything else as it is.
  private void Append(Variable buffer, V value, Span span)
  {
    // a round giving none adds nothing, as on the VM, whatever the items are
    var element = ((ListTypeSymbol)buffer.Type).Element;
    if (IsVoid(value.Type))
    {
      return;
    }

    if (value.Type is OptionalTypeSymbol && element is not OptionalTypeSymbol)
    {
      var present = IsPresent(value);
      var add = NewLabel("for.add");
      var skip = NewLabel("for.skip");
      Terminate($"br i1 {present}, label %{add}, label %{skip}");
      StartBlock(add);
      AppendItem(buffer, Coerce(Unwrap(value), element, span));
      StartBlock(skip);
      return;
    }

    AppendItem(buffer, Coerce(value, element, span));
  }

  private void AppendItem(Variable buffer, V item)
  {
    if (IsDead(item))
    {
      return;
    }

    var slot = Spill(item);
    var list = Temp();
    Emit($"{list} = load ptr, ptr {buffer.Pointer}");
    var grown = Temp();
    Emit($"{grown} = call ptr @fors_list_append(ptr {list}, ptr {slot})");
    Emit($"store ptr {grown}, ptr {buffer.Pointer}");
  }

  // Patterns that take a tuple apart (`-> (a, b)`, `for (k, v)`): each name
  // gets its item, the items no name takes are released.
  private void BindPattern(V value, TuplePattern pattern, bool mutable, bool top)
  {
    if (value.Type is not TupleTypeSymbol tuple || tuple.Elements.Count != pattern.Elements.Count)
    {
      Discard(value);
      Unsupported("taking this apart", pattern.Span);
      return;
    }

    for (var i = 0; i < pattern.Elements.Count; i++)
    {
      var item = ExtractItem(value, i);
      switch (pattern.Elements[i])
      {
        case BindingPattern binding:
        {
          var type = Declared(binding.Span) ?? item.Type;
          Store(Declare(binding.Name, type, top, mutable), Coerce(item, type, binding.Span));
          break;
        }
        case TuplePattern inner:
          BindPattern(item, inner, mutable, top);
          break;
        default:
          Release(item);
          break;
      }
    }
  }

  // `(b, a) => (a, b)`: the whole value first, then each name its item.
  private void AssignPattern(V value, TuplePattern targets)
  {
    if (value.Type is not TupleTypeSymbol tuple || tuple.Elements.Count != targets.Elements.Count)
    {
      Discard(value);
      Unsupported("assigning this", targets.Span);
      return;
    }

    for (var i = 0; i < targets.Elements.Count; i++)
    {
      var item = ExtractItem(value, i);
      switch (targets.Elements[i])
      {
        case BindingPattern binding when Lookup(binding.Name) is { } variable:
          AssignVariable(variable, item, binding.Span);
          break;
        case TuplePattern inner:
          AssignPattern(item, inner);
          break;
        default:
          Release(item);
          break;
      }
    }
  }

  // Reference counting

  // A value nothing takes: whatever it holds goes.
  private void Discard(V value)
  {
    if (!IsDead(value))
    {
      Release(value);
    }
  }

  private void ReleaseVariable(Variable variable)
  {
    Release(Load(variable, retain: false));
    if (_f.Checks)
    {
      // empty again, so the unwind block never releases it twice
      Emit($"store {Ir(variable.Type)} {Zero(variable.Type)}, ptr {variable.Pointer}");
    }
  }

  private void PushScope()
  {
    _scopes.Add([]);
    _owned.Add([]);
    _f.DebugScopes.Add(null);
  }

  // Ends the innermost scope, releasing its variables' values (unless the
  // code here never runs, after a jump that released them).
  private void PopScope()
  {
    if (!_f.Terminated)
    {
      ReleaseScope(_owned[^1]);
    }

    _scopes.RemoveAt(_scopes.Count - 1);
    _owned.RemoveAt(_owned.Count - 1);
    if (_f.DebugScopes.Count > 0)
    {
      _f.DebugScopes.RemoveAt(_f.DebugScopes.Count - 1);
    }
  }

  // Before a jump out of scopes: releases the values of every scope from
  // `first` on, innermost first, leaving the scopes open for the code after.
  private void ReleaseScopesFrom(int first)
  {
    for (var i = _owned.Count - 1; i >= first; i--)
    {
      ReleaseScope(_owned[i]);
    }
  }

  private void ReleaseScope(List<Variable> variables)
  {
    for (var i = variables.Count - 1; i >= 0; i--)
    {
      ReleaseVariable(variables[i]);
    }
  }

  // Names

  private bool IsBuiltin(string name) => !_functions.ContainsKey(name) && Lookup(name) is null;

  private Variable? Lookup(string name)
  {
    for (var i = _scopes.Count - 1; i >= 0; i--)
    {
      if (_scopes[i].TryGetValue(name, out var variable))
      {
        return variable;
      }
    }

    return _globals.GetValueOrDefault(name);
  }

  // A new global for a top-level bind; binding the name again makes another.
  private Variable Global(string name, TypeSymbol type, bool mutable = false)
  {
    // the second bind of a name has .1, … (in the order of main's code)
    var count = _globalBinds.GetValueOrDefault(name);
    _globalBinds[name] = count + 1;
    var pointer = $"@g.{Mangle(name)}{(count == 0 ? "" : $".{count}")}";
    _globalDefinitions.Append($"{pointer} = internal global {Ir(type)} {Zero(type)}{DescribeGlobal(name, type)}\n");
    var variable = new Variable(pointer, type);
    _globals[name] = variable;
    if (IsCounted(type))
    {
      _ownedGlobals.Add(variable);
      if (!mutable)
      {
        _immutableGlobals.Add(variable);
      }
    }

    return variable;
  }

  // A parameter's says which (from 1), for a debugger.
  private Variable Local(string name, TypeSymbol type, bool owned = true, int argument = 0)
  {
    var variable = new Variable(Alloca(Ir(type), name), type, owned);
    _scopes[^1][name] = variable;
    DescribeLocal(name, variable.Pointer, type, argument);
    if (IsCounted(type) && owned)
    {
      _owned[^1].Add(variable);
      if (_f.Checks)
      {
        // empty until it is given a value, for the unwind block
        _f.Allocas.Append($"  store {Ir(type)} {Zero(type)}, ptr {variable.Pointer}\n");
        _f.Owned.Add(variable);
      }
    }

    return variable;
  }

  // A variable's value: a reference of its own unless retain is false.
  private V Load(Variable variable, bool retain = true)
  {
    var value = Temp();
    Emit($"{value} = load {Ir(variable.Type)}, ptr {variable.Pointer}");
    var loaded = new V(value, variable.Type);
    if (retain)
    {
      Retain(loaded);
    }

    return loaded;
  }

  private string Alloca(string type, string name)
  {
    var pointer = $"%v.{Mangle(name)}.{_f.Next++}";
    _f.Allocas.Append($"  {pointer} = alloca {type}\n");
    return pointer;
  }

  // A value put in memory, for a function that takes its address.
  private string Spill(V value)
  {
    var slot = Alloca(Ir(value.Type), "slot");
    Emit($"store {Ir(value.Type)} {value.Ir}, ptr {slot}");
    return slot;
  }

  // A name as part of an LLVM local's (`%v.name.3`): a character LLVM won't
  // take there (the `·` of a name the compiler makes) as its code in hex;
  // the counter after it keeps every local apart.
  private static string Mangle(string name) =>
    name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.')
      ? name
      : string.Concat(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' ? $"{c}" : $"${(int)c:x}"));

  // Bytes for the runtime to read (a file's name, an error's message, a
  // piece of text to write), as a constant of their UTF-8 bytes; each once.
  private (string Name, int Length) String(string text)
  {
    if (_strings.TryGetValue(text, out var known))
    {
      return known;
    }

    var (bytes, length) = Bytes(text);
    var name = $"@s.{Token($"s {text}")}";
    _stringDefinitions.Append($"{name} = private unnamed_addr constant [{length} x i8] {bytes}\n");
    _strings[text] = (name, length);
    return (name, length);
  }

  // A text literal: a constant with the header of any text, its count -1
  // so it is never changed or freed; each one once.
  private string Text(string text)
  {
    if (_texts.TryGetValue(text, out var known))
    {
      return known;
    }

    var (bytes, length) = Bytes(text);
    var name = $"@text.{Token($"text {text}")}";
    _stringDefinitions.Append($"{name} = private unnamed_addr constant {{ i64, i64, [{length} x i8] }} "
                              + $"{{ i64 -1, i64 {length}, [{length} x i8] {bytes} }}, align 8\n");
    _texts[text] = name;
    return name;
  }

  // Bytes as a constant with the header of any bytes (text's), its count -1
  // so it is never changed or freed.
  private string BytesConstant(byte[] data)
  {
    var (bytes, length) = Bytes(data);
    var name = $"@bytes.{Token($"bytes {Convert.ToHexString(data)}")}";
    if (!_made.Add(name))
    {
      return name;
    }

    _stringDefinitions.Append($"{name} = private unnamed_addr constant {{ i64, i64, [{length} x i8] }} "
                              + $"{{ i64 -1, i64 {length}, [{length} x i8] {bytes} }}, align 8\n");
    return name;
  }

  // Text's UTF-8 bytes as an LLVM constant, `c"…"` with anything but plain
  // printable ASCII written as \XX.
  private static (string Constant, int Length) Bytes(string text) => Bytes(Encoding.UTF8.GetBytes(text));

  private static (string Constant, int Length) Bytes(byte[] bytes)
  {
    var escaped = new StringBuilder();
    foreach (var b in bytes)
    {
      if (b is >= 0x20 and < 0x7f and not (byte)'"' and not (byte)'\\')
      {
        escaped.Append((char)b);
      }
      else
      {
        escaped.Append('\\').Append(b.ToString("X2", CultureInfo.InvariantCulture));
      }
    }

    return ($"c\"{escaped}\"", bytes.Length);
  }

  // Writing instructions

  private void Emit(string instruction)
  {
    if (_f.Terminated)
    {
      // code after a jump never runs, but must be in a block of its own
      _f.Label = NewLabel("dead");
      _f.Code.Append($"{_f.Label}:\n");
      _f.Terminated = false;
    }

    _f.Code.Append("  ").Append(instruction);
    if (_f.Subprogram is not null)
    {
      _f.Code.Append(", !dbg ").Append(_f.Location);
    }

    _f.Code.Append('\n');
  }

  private void Terminate(string instruction)
  {
    Emit(instruction);
    _f.Terminated = true;
  }

  // Starts a block. The block before, unless it already ended, goes on to
  // jumpTo, or straight into this one (a loop's body jumps back to its
  // condition, an if's branch to its end).
  private void StartBlock(string label, string? jumpTo = null)
  {
    if (!_f.Terminated)
    {
      Terminate($"br label %{jumpTo ?? label}");
    }

    _f.Code.Append($"{label}:\n");
    _f.Label = label;
    _f.Terminated = false;
  }

  private string Temp() => $"%t{_f.Next++}";

  private string NewLabel(string hint) => $"{hint}.{_f.Next++}";

  // The name of a function written for the one being written, a lambda or
  // a group of local functions: its own, followed by suffix and a count of
  // its own.
  private string Inner(string kind) =>
    _f.Owner.Length > 0 ? Named(_f.Owner, $".{kind}{_f.Next++}") : $"@{kind}.{_unowned++}";

  private int _unowned;

  // A symbol with a suffix, inside its quotes if it has them.
  private static string Named(string symbol, string suffix) =>
    symbol.EndsWith('"') ? $"{symbol[..^1]}{suffix}\"" : $"{symbol}{suffix}";

  // A short name for key, the same in every build of the program (unlike a
  // count of the ones before it), so the code using it is the same IR when
  // it didn't change (see LlvmSplitter). Two keys with one hash, which is
  // all but impossible, get one more character.
  private readonly Dictionary<string, string> _tokens = [];
  private readonly HashSet<string> _taken = [];

  private string Token(string key)
  {
    if (_tokens.TryGetValue(key, out var token))
    {
      return token;
    }

    var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    token = hash[..10];
    for (var n = 1; !_taken.Add(token); n++)
    {
      token = $"{hash[..10]}x{n}";
    }

    _tokens[key] = token;
    return token;
  }

  private bool IsDead(V value) => _f.Terminated || value.Type == TypeSymbol.Never;

  private static Expression Unparenthesized(Expression expression) =>
    expression is ParenthesizedExpression p ? Unparenthesized(p.Inner) : expression;

  private V Unsupported(string what, Span span)
  {
    diagnostics.Report($"the native backend doesn't support {what} yet", span);
    return V.Never;
  }

  private static string Describe(object node) => node switch
  {
    MapLiteralExpression => "maps",
    LambdaExpression => "lambdas",
    RangeExpression => "ranges outside a for",
    EndlessRangeExpression => "endless ranges",
    LocalFunctionStatement => "local functions",
    ReturnStatement => "return at the top level",
    FanOutExpression => "fan-out",
    TryExpression => "'?'",
    _ => node.GetType().Name.Replace("Expression", "").Replace("Statement", "").ToLowerInvariant(),
  };
}
