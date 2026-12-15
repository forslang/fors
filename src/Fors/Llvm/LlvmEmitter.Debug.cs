using System.Globalization;
using System.Text;
using Fors.Checking;
using Fors.Syntax;

namespace Fors.Llvm;

// Debug information (DWARF, or CodeView on Windows) for a debug build, so a
// native debugger (lldb, gdb, Visual Studio's) can stop at a line of the
// program, step through it, show the calls that led there and the local
// variables. Each function of the program and its modules (not the
// standard library's, whose source isn't on disk) is a subprogram, and each
// instruction in it has the place of the statement it was written for; the
// program's top-level code is the subprogram "main". Locals and top-level
// variables are described with their types: an int, a float and a bool as
// they are; any other value as a typedef named by its Fors type, of a
// typedef named by its type's descriptor (`desc.<id>`), of a struct of
// its size without members (`fors.pointer` for one held by a pointer). The
// debugger's script for Fors values (editors/vscode/lldb/fors_lldb.py)
// finds the descriptor by that name and has the paused program write the
// value (the runtime's fors_debug_show), so it shows as Fors prints it.
internal sealed partial class LlvmEmitter
{
  // Whether to write debug information.
  public bool DebugInfo { get; init; }

  // The metadata written so far, by number, and the numbers of the nodes
  // that are the same wherever they are used.
  private readonly List<string> _debugNodes = [];
  private readonly Dictionary<string, string> _debugShared = [];
  private readonly Dictionary<string, string> _debugFiles = [];
  private readonly Dictionary<TypeSymbol, string?> _debugTypes = [];
  private readonly List<string> _debugGlobals = [];
  private readonly SortedSet<string> _debugDescs = new(StringComparer.Ordinal);
  private readonly Queue<TypeSymbol> _debugShapesWanted = [];
  private readonly List<string> _debugShapes = [];
  private string? _debugUnit;

  // A node of its own (a subprogram, a variable), by its number.
  private string DebugNode(string text, bool distinct = false)
  {
    var id = $"!{_debugNodes.Count}";
    _debugNodes.Add(distinct ? "distinct " + text : text);
    return id;
  }

  // A node that is the same wherever it is used (a place, a type).
  private string SharedDebugNode(string text)
  {
    if (!_debugShared.TryGetValue(text, out var id))
    {
      id = DebugNode(text);
      _debugShared[text] = id;
    }

    return id;
  }

  private static string DebugString(string text)
  {
    var escaped = new StringBuilder();
    foreach (var b in Encoding.UTF8.GetBytes(text))
    {
      if (b is < 0x20 or >= 0x7F or (byte)'"' or (byte)'\\')
      {
        escaped.Append('\\').Append(b.ToString("X2", CultureInfo.InvariantCulture));
      }
      else
      {
        escaped.Append((char)b);
      }
    }

    return $"\"{escaped}\"";
  }

  // The compile unit, numbered when first needed and written last, when
  // the top-level variables it lists are known.
  private string DebugUnit => _debugUnit ??= DebugNode("");

  private string DebugFile(Position position)
  {
    var path = Path.GetFullPath(position.File ?? file);
    if (!_debugFiles.TryGetValue(path, out var id))
    {
      id = SharedDebugNode($"!DIFile(filename: {DebugString(Path.GetFileName(path))}, "
                           + $"directory: {DebugString(Path.GetDirectoryName(path) ?? "")})");
      _debugFiles[path] = id;
    }

    return id;
  }

  // Starts the function's subprogram: its name as the debugger shows it
  // (as its frame's name, rather than its symbol; a generic function's copy
  // as the function, a standard library function as std.<module>.<name>,
  // which the debugger's script steps over), and where it is declared.
  private void StartSubprogram(string name, Span span)
  {
    if (!DebugInfo)
    {
      return;
    }

    if (name.IndexOf('·') is > 0 and var copy)
    {
      name = name[..copy];
    }

    _f.LibrarySubprogram = IsLibrary(span);
    if (_f.LibrarySubprogram && span.Start.File is { } file && Pipeline.StandardModuleOf(file) is var module)
    {
      name = $"{module ?? "std"}.{name}";
    }

    var fileNode = DebugFile(span.Start);
    _f.SubprogramFile = fileNode;
    // its type has its result's (the parameters' come from their
    // variables), so a debugger can call it and read what it gives
    var result = IsVoid(_returns) || _returns == TypeSymbol.Never ? null : DebugType(_returns);
    var type = SharedDebugNode($"!DISubroutineType(types: !{{{result ?? "null"}}})");
    var line = span.Start.Line.ToString(CultureInfo.InvariantCulture);
    _f.Subprogram = DebugNode($"!DISubprogram(name: {DebugString(name)}, "
                              + $"scope: {fileNode}, file: {fileNode}, line: {line}, type: {type}, scopeLine: {line}, "
                              + $"spFlags: DISPFlagDefinition, unit: {DebugUnit})", distinct: true);
    // what comes before the first statement (the parameters stored) has no
    // line, so a debugger stepping in stops at the first statement, with
    // the parameters there
    _f.Location = SharedDebugNode($"!DILocation(line: 0, scope: {_f.Subprogram})");
  }

  // Whether a place is shown as it is: any but the standard library's,
  // which is only in its own functions (line 0 where the compiler wrote its
  // code into the program's functions, so stepping through them stays in
  // the program's code).
  private bool IsShownPlace(Span span) => !IsLibrary(span) || _f.LibrarySubprogram;

  // What a function's `define` ends with: its subprogram, if it has one.
  private string DebugAttachment => _f.Subprogram is { } subprogram ? $" !dbg {subprogram}" : "";

  // The place of a statement, or of a function's start: in the innermost
  // block with variables (or the function's subprogram), or in another
  // file's code written into it (a module's top-level code, which main
  // runs); the standard library's code written into the program's
  // functions has none (line 0), so a debugger steps over it.
  private string DebugLocation(Position position)
  {
    var (scope, scopeFile) = InnermostDebugScope();
    if (!_f.LibrarySubprogram && position.File is { } library && Pipeline.IsStandardLibraryFile(library))
    {
      return SharedDebugNode($"!DILocation(line: 0, scope: {scope})");
    }

    var fileNode = DebugFile(position);
    if (fileNode != scopeFile)
    {
      scope = SharedDebugNode($"!DILexicalBlockFile(scope: {scope}, file: {fileNode}, discriminator: 0)");
    }

    return SharedDebugNode($"!DILocation(line: {position.Line.ToString(CultureInfo.InvariantCulture)}, "
                           + $"column: {position.Column.ToString(CultureInfo.InvariantCulture)}, scope: {scope})");
  }

  private (string Node, string File) InnermostDebugScope()
  {
    for (var i = _f.DebugScopes.Count - 1; i > 0; i--)
    {
      if (_f.DebugScopes[i] is { } block)
      {
        return block;
      }
    }

    return (_f.Subprogram!, _f.SubprogramFile!);
  }

  // The lexical block of the innermost open scope, made where the
  // statement being written starts, in the innermost block around it that
  // has one (scopes without variables have none).
  private string StartDebugScope()
  {
    var (parent, file) = InnermostDebugScope();
    var (line, column) = (0, 0);
    if (_f.Statement is { } statement && IsShownPlace(statement))
    {
      file = DebugFile(statement.Start);
      (line, column) = (statement.Start.Line, statement.Start.Column);
    }

    var node = DebugNode($"!DILexicalBlock(scope: {parent}, file: {file}, "
                         + $"line: {line.ToString(CultureInfo.InvariantCulture)}, "
                         + $"column: {column.ToString(CultureInfo.InvariantCulture)})", distinct: true);
    _f.DebugScopes[^1] = (node, file);
    return node;
  }

  // Gives the instructions written from here the statement's place, giving
  // back the place they had.
  private (string? Location, Span? Span) EnterStatement(Statement statement)
  {
    var before = (_f.Location, _f.Statement);
    _f.Statement = statement.Span;
    if (_f.Subprogram is not null)
    {
      _f.Location = DebugLocation(statement.Span.Start);
    }

    return before;
  }

  private void LeaveStatement((string? Location, Span? Span) before) =>
    (_f.Location, _f.Statement) = before;

  // A local variable at its alloca: its name, where it is declared (the
  // statement being written) and in which block (the scope it is declared
  // in, so a loop's variables are seen only in the loop), and for a
  // parameter its position (from 1).
  private void DescribeLocal(string name, string pointer, TypeSymbol type, int argument = 0)
  {
    if (_f.Subprogram is null || _f.Location is null || !IsShownName(name) || DebugType(type) is not { } typeNode)
    {
      return;
    }

    var scope = _f.Subprogram;
    if (argument == 0 && _f.DebugScopes.Count > 1 && _f.DebugScopes[^1] is null)
    {
      // the block starts here: what is written from here is in it
      scope = StartDebugScope();
      if (_f.Statement is { } at)
      {
        _f.Location = DebugLocation(at.Start);
      }
    }
    else if (argument == 0)
    {
      scope = InnermostDebugScope().Node;
    }

    if (argument == 0 && Ir(type) is "ptr" or ['{', ..])
    {
      // empty from the function's start, so one shown before it is given
      // a value isn't shown from whatever was in its memory
      _f.Allocas.Append($"  store {Ir(type)} {Zero(type)}, ptr {pointer}\n");
    }

    var span = _f.Statement;
    var line = span is { } s1 && IsShownPlace(s1) ? s1.Start.Line : 0;
    var fileNode = span is { } s ? DebugFile(s.Start) : DebugFile(new Position(0, 1, 1));
    var arg = argument > 0 ? $"arg: {argument.ToString(CultureInfo.InvariantCulture)}, " : "";
    var variable = DebugNode($"!DILocalVariable(name: {DebugString(name)}, {arg}scope: {scope}, "
                             + $"file: {fileNode}, line: {line.ToString(CultureInfo.InvariantCulture)}, type: {typeNode})");
    Emit($"call void @llvm.dbg.declare(metadata ptr {pointer}, metadata {variable}, metadata !DIExpression())");
  }

  // A top-level variable: its global's attachment, or "" without one.
  private string DescribeGlobal(string name, TypeSymbol type)
  {
    if (!DebugInfo || !IsShownName(name) || DebugType(type) is not { } typeNode || _f.Statement is not { } span
        || IsLibrary(span))
    {
      return "";
    }

    var fileNode = DebugFile(span.Start);
    var variable = DebugNode($"!DIGlobalVariable(name: {DebugString(name)}, scope: {DebugUnit}, file: {fileNode}, "
                             + $"line: {span.Start.Line.ToString(CultureInfo.InvariantCulture)}, type: {typeNode}, "
                             + "isLocal: true, isDefinition: true)", distinct: true);
    var expression = DebugNode($"!DIGlobalVariableExpression(var: {variable}, expr: !DIExpression())");
    _debugGlobals.Add(expression);
    return $", !dbg {expression}";
  }

  // A name the program wrote, not one the compiler made up.
  private static bool IsShownName(string name) =>
    name.Length > 0 && name != "_" && (char.IsLetter(name[0]) || name[0] == '_')
    && name.All(c => char.IsLetterOrDigit(c) || c == '_');

  // How a debugger sees a value of the type: null for one it can't be
  // shown as yet (a tuple, an optional held beside a flag).
  private string? DebugType(TypeSymbol type)
  {
    if (_debugTypes.TryGetValue(type, out var known))
    {
      return known;
    }

    var name = DebugString(type.ToString());
    string? node = null;
    if (type == TypeSymbol.Int)
    {
      // a typedef, as lldb names a basic type as C would (long)
      node = SharedDebugNode("!DIDerivedType(tag: DW_TAG_typedef, name: \"int\", "
                             + $"baseType: {SharedDebugNode("!DIBasicType(name: \"int\", size: 64, encoding: DW_ATE_signed)")})");
    }
    else if (type == TypeSymbol.Float)
    {
      node = SharedDebugNode("!DIDerivedType(tag: DW_TAG_typedef, name: \"float\", "
                             + $"baseType: {SharedDebugNode("!DIBasicType(name: \"float\", size: 64, encoding: DW_ATE_float)")})");
    }
    else if (type == TypeSymbol.Bool)
    {
      node = SharedDebugNode("!DIBasicType(name: \"bool\", size: 8, encoding: DW_ATE_boolean)");
    }
    else if (Ir(type) is var ir && (ir == "ptr" || ir.StartsWith('{')))
    {
      var desc = Desc(type);
      _debugDescs.Add(desc);
      _debugShapesWanted.Enqueue(type);
      // a struct without members either way, so a debugger shows only
      // what the script gives (not an address first) and no children
      var held = SharedDebugNode($"!DICompositeType(tag: DW_TAG_structure_type, "
                                 + $"name: {(ir == "ptr" ? "\"fors.pointer\"" : "\"fors.value\"")}, "
                                 + $"size: {(Layout(type).Size * 8).ToString(CultureInfo.InvariantCulture)}, "
                                 + $"elements: {SharedDebugNode("!{}")})");
      var described = SharedDebugNode($"!DIDerivedType(tag: DW_TAG_typedef, name: {DebugString(desc[1..])}, baseType: {held})");
      node = SharedDebugNode($"!DIDerivedType(tag: DW_TAG_typedef, name: {name}, baseType: {described})");
    }

    _debugTypes[type] = node;
    return node;
  }

  // What a value of each type described holds, for a debugger to show as
  // its children: a struct named `fors.<kind>.desc.<id>` whose members are
  // them, each named and of its type, at its offset in the value's block (a
  // struct's, an enum case's) or in the value itself (a tuple's, an
  // optional's). Kept in the compile unit's retained types, as no variable
  // has them. Each member's type is described too, which may want more.
  //
  //   struct    the fields, after the block's count
  //   tuple     the elements
  //   optional  `value`: in its slot, or after the flag saying it's there
  //   list      `item`, of the item type (the items follow the list's header)
  //   set       `item`, as a list
  //   map       `key` and `value`, as in an entry
  //   enum      a member per case, in order, of a struct of its values,
  //             after the block's count and the case's number
  private void DescribeShapes()
  {
    if (!DebugInfo)
    {
      return;
    }

    while (_debugShapesWanted.TryDequeue(out var type))
    {
      var desc = Desc(type)[1..];
      var shape = type switch
      {
        StructTypeSymbol s => ("struct", ShapeMembers([TypeSymbol.Int, .. s.Fields.Select(f => f.Type)],
          [null, .. s.Fields.Select(f => f.Name)])),
        TupleTypeSymbol t => ("tuple", ShapeMembers(t.Elements, [.. t.Elements.Select((_, i) => (string?)$"{i}")])),
        OptionalTypeSymbol o when IsPointer(o.Inner) => ("optional", ShapeMembers([o.Inner], ["value"])),
        OptionalTypeSymbol o when !IsVoid(o.Inner) => ("optional", ShapeMembers([TypeSymbol.Bool, o.Inner], [null, "value"])),
        ListTypeSymbol l => ("list", ShapeMembers([l.Element], ["item"])),
        SetTypeSymbol s => ("set", ShapeMembers([s.Element], ["item"])),
        MapTypeSymbol m => ("map", ShapeMembers([m.Key, m.Value], ["key", "value"])),
        EnumTypeSymbol e => ("enum", e.Definition.Cases.Select(c =>
        {
          var values = e.ValueTypes(c);
          var names = c.Declaration.ValueNames?.Select(n => n.Text).ToList();
          var fields = ShapeMembers([TypeSymbol.Int, TypeSymbol.Int, .. values],
            [null, null, .. values.Select((_, i) => (string?)(names is { } named && i < named.Count ? named[i] : $"{i}"))]);
          var block = SharedDebugNode($"!DICompositeType(tag: DW_TAG_structure_type, name: {DebugString($"fors.case.{desc}.{c.Index}")}, "
                                      + $"size: 0, elements: {SharedDebugNode($"!{{{string.Join(", ", fields)}}}")})");
          return SharedDebugNode($"!DIDerivedType(tag: DW_TAG_member, name: {DebugString(c.Name)}, baseType: {block}, size: 0, offset: 0)");
        }).ToList()),
        _ => (null, []),
      };
      if (shape is (string kind, var members))
      {
        _debugShapes.Add(SharedDebugNode($"!DICompositeType(tag: DW_TAG_structure_type, name: {DebugString($"fors.{kind}.{desc}")}, "
                                         + $"size: 0, elements: {SharedDebugNode($"!{{{string.Join(", ", members)}}}")})"));
      }
    }
  }

  // Members for the named values of a block laid out as C would lay out
  // the types (a null name is there only for the offsets: a count, a case's
  // number, an optional's flag), of the types a debugger can show.
  private List<string> ShapeMembers(IReadOnlyList<TypeSymbol> types, IReadOnlyList<string?> names)
  {
    var members = new List<string>();
    var offset = 0;
    for (var i = 0; i < types.Count; i++)
    {
      var (size, align) = Layout(types[i]);
      offset = (offset + align - 1) / align * align;
      if (names[i] is { } name && !IsVoid(types[i]) && DebugType(types[i]) is { } typeNode)
      {
        members.Add(SharedDebugNode($"!DIDerivedType(tag: DW_TAG_member, name: {DebugString(name)}, baseType: {typeNode}, "
                                    + $"size: {(size * 8).ToString(CultureInfo.InvariantCulture)}, "
                                    + $"offset: {(offset * 8).ToString(CultureInfo.InvariantCulture)})"));
      }

      offset += size;
    }

    return members;
  }

  // What the debugger's script calls, kept by the linker (which drops what
  // nothing uses): the runtime's fors_debug_show and fors_debug_item, and the
  // descriptors of the types described.
  private string DebugKept()
  {
    if (_debugDescs.Count == 0 && _debugEntries.Count == 0)
    {
      return "";
    }

    string[] runtime = ["@fors_debug_show", "@fors_debug_item", "@fors_debug_call", "@fors_debug_call_end"];
    var names = runtime.Concat(_debugDescs).Concat(_debugEntries).ToList();
    var kept = string.Join(", ", names.Select(name => $"ptr {name}"));
    return "declare ptr @fors_debug_show(ptr, ptr, i64)\ndeclare ptr @fors_debug_item(ptr, i64)\n"
           + "declare void @fors_debug_call(ptr, ptr, ptr)\ndeclare ptr @fors_debug_call_end()\n"
           + $"@fors.debug.kept = internal constant [{names.Count.ToString(CultureInfo.InvariantCulture)} x ptr] [{kept}]\n"
           + "@llvm.used = appending global [1 x ptr] [ptr @fors.debug.kept], section \"llvm.metadata\"\n";
  }

  // The entries a debugger calls a function through (see DebugEntries).
  private readonly List<string> _debugEntries = [];

  // For a debugger to call the function, in a debug build: `<symbol>.debug
  // (ptr %args, ptr %result)` reads each argument from the slot the
  // pointer at its place in %args points to, takes a reference to it (the
  // function owns its arguments, and the debugger's are only lent), calls
  // the function and stores what it gives in %result; `<symbol>.debug.
  // release(ptr %args, ptr %result)` gives that up. Through them a debugger
  // needs no calling convention but C's for two pointers, whatever the
  // function's values are (an optional or a tuple goes in registers as LLVM
  // sees fit); it runs them with the runtime's fors_debug_call.
  private string DebugEntries(string symbol, FunctionTypeSymbol type)
  {
    if (!DebugInfo)
    {
      return "";
    }

    var entry = EntryName(symbol, ".debug");
    var release = EntryName(symbol, ".debug.release");
    var returns = type.ReturnType;
    var saved = _f;
    StartFunction(inMain: false, TypeSymbol.None);
    var arguments = new List<string>();
    for (var i = 0; i < type.Parameters.Count; i++)
    {
      var parameter = type.Parameters[i];
      var at = Temp();
      Emit($"{at} = getelementptr inbounds ptr, ptr %args, i64 {i.ToString(CultureInfo.InvariantCulture)}");
      var slot = Temp();
      Emit($"{slot} = load ptr, ptr {at}");
      var value = Temp();
      Emit($"{value} = load {Ir(parameter)}, ptr {slot}");
      Retain(new V(value, parameter));
      arguments.Add($"{Ir(parameter)} {value}");
    }

    var call = $"call {ReturnIr(returns)} {symbol}({string.Join(", ", arguments)})";
    if (IsVoid(returns))
    {
      Emit(call);
    }
    else
    {
      var result = Temp();
      Emit($"{result} = {call}");
      Emit($"store {Ir(returns)} {result}, ptr %result");
    }

    Terminate("ret void");
    var text = $"define internal void {entry}(ptr %args, ptr %result) {{\nentry:\n{BodyText()}}}\n\n";

    StartFunction(inMain: false, TypeSymbol.None);
    if (!IsVoid(returns))
    {
      var value = Temp();
      Emit($"{value} = load {Ir(returns)}, ptr %result");
      Release(new V(value, returns));
    }

    Terminate("ret void");
    text += $"define internal void {release}(ptr %args, ptr %result) {{\nentry:\n{BodyText()}}}\n\n";
    _f = saved;
    _debugEntries.Add(entry);
    _debugEntries.Add(release);
    return text;
  }

  // `@name.debug`, or `@"name.debug"` for a quoted name.
  private static string EntryName(string symbol, string suffix) =>
    symbol.EndsWith('"') ? $"{symbol[..^1]}{suffix}\"" : $"{symbol}{suffix}";

  // The metadata, after the functions: the compile unit and the module's
  // flags saying which debug information to write.
  private string DebugMetadata()
  {
    if (_debugUnit is null)
    {
      return "";
    }

    var retained = _debugShapes.Count > 0 ? $", retainedTypes: {SharedDebugNode($"!{{{string.Join(", ", _debugShapes)}}}")}" : "";
    var globals = _debugGlobals.Count > 0 ? $", globals: {SharedDebugNode($"!{{{string.Join(", ", _debugGlobals)}}}")}" : "";
    _debugNodes[int.Parse(_debugUnit[1..], CultureInfo.InvariantCulture)] =
      $"distinct !DICompileUnit(language: DW_LANG_C, file: {DebugFile(new Position(0, 1, 1))}, producer: \"fors\", "
      + $"isOptimized: false, runtimeVersion: 0, emissionKind: FullDebug{globals}{retained})";
    var format = DebugNode(OperatingSystem.IsWindows() ? "!{i32 2, !\"CodeView\", i32 1}" : "!{i32 7, !\"Dwarf Version\", i32 5}");
    var version = DebugNode("!{i32 2, !\"Debug Info Version\", i32 3}");
    var text = new StringBuilder();
    text.Append('\n');
    text.Append($"!llvm.dbg.cu = !{{{_debugUnit}}}\n");
    text.Append($"!llvm.module.flags = !{{{format}, {version}}}\n");
    for (var i = 0; i < _debugNodes.Count; i++)
    {
      text.Append($"!{i.ToString(CultureInfo.InvariantCulture)} = {_debugNodes[i]}\n");
    }

    return text.ToString();
  }
}
