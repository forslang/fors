using Fors.Checking;
using Fors.Llvm;
using Fors.Syntax;

namespace Fors;

// The program as textual LLVM IR (the native backend), or the diagnostics
// of compiling it: the usual errors, or else what the native backend
// doesn't support yet.
// Refused: the program compiles, but the native backend doesn't support
// something in it yet; its Diagnostics say what.
// Inputs: what the build read (see BuildInputs), or null when building
// again could give another program (its comptime code read the clock).
public sealed record LlvmResult(string Text, IReadOnlyList<Diagnostic> Diagnostics, IReadOnlyList<Diagnostic> Warnings,
  bool Refused = false, IReadOnlyList<BuildInput>? Inputs = null);

public static partial class Pipeline
{
  // sourceName is the source's path, as given, which runtime errors name.
  // With tests, an executable that runs the file's test whose number it is
  // given rather than its top-level code (see the runtime's test module).
  // With trace, one that traces every pipe stage of the program and its
  // modules to stderr as it runs, as `fors run --trace` does on the VM.
  // With debugInfo, debug information for a native debugger (see
  // LlvmEmitter.Debug).
  // With a cache, the modules it holds as they were checked are used again
  // where they can be (see ModuleCache), as the editor does, and those
  // checked afresh are kept in it: `fors run --watch` keeps one between
  // its builds.
  public static LlvmResult EmitLlvm(string source, string sourceName, bool tests = false, bool wasm = false,
    bool trace = false, bool debugInfo = false, ModuleCache? cache = null)
  {
    // the text of each file traced, by its path ("" for the main file),
    // which the labels are cut from
    var sources = new Dictionary<string, string> { [""] = source };
    // the trace's columns as wide as the VM's, measured in the program
    // compiled for it with the trace
    var widths = (0, 0);
    _comptimeFacts = [];
    _recordingBuild = true;
    (ProgramNode? Program, TypeChecker? Checker, IReadOnlyList<TypeChecker> Modules, IReadOnlyList<Diagnostic> Warnings,
      IReadOnlyList<Diagnostic>? Diagnostics) checkedProgram;
    List<BuildInput>? comptimeFacts;
    try
    {
      ReuseFrom = cache;
      KeepTraitWrites = cache is not null;
      checkedProgram = CheckProgramWithChecker(source, sourceName,
        (loaded, _) =>
        {
          foreach (var module in loaded.Where(m => !IsStandardLibraryFile(m.File)))
          {
            sources[module.File] = module.Source;
          }
        }, trace ? MeasureTrace : null);
    }
    finally
    {
      comptimeFacts = _recordingBuild ? _comptimeFacts : null;
      (_comptimeFacts, _recordingBuild) = (null, false);
      KeepTraitWrites = false;
    }

    var (program, checker, modules, warnings, diagnostics) = checkedProgram;
    void MeasureTrace(Bytecode.Chunk chunk)
    {
      var layout = Runtime.TraceLayout.Measure(chunk);
      widths = (layout.PositionWidth, layout.LabelWidth);
    }

    if (program is null || checker is null)
    {
      return new LlvmResult("", diagnostics ?? [], warnings);
    }

    try
    {
      var bag = new DiagnosticBag();
      var text = new LlvmEmitter(sourceName, NativeInputsFor(checker, modules, Path.GetFullPath(ModuleRoot(sourceName))), bag)
      {
        Wasm = wasm,
        DebugInfo = debugInfo && !wasm,
        TraceSources = trace ? sources : null,
        TraceWidths = widths,
      }.Emit(program, tests);
      return text is null
        ? new LlvmResult("", [.. bag.OrderBy(d => d.Span.Start.Index)], warnings, Refused: true)
        : new LlvmResult(text, [], warnings, Inputs: comptimeFacts is null
          ? null
          : BuildInputsOf(sourceName, sources.Where(s => s.Key.Length > 0).Select(s => (s.Key, s.Value)), comptimeFacts));
    }
    finally
    {
      // the impls it registered on its modules' traits, left on for this
      // (see KeepTraitWrites): taken off, so the traits are as the modules
      // were checked, for the next build
      checker.UndoTraitWrites();
    }
  }

  // The program as the checker checked it, with the type it found for each
  // expression; or the diagnostics of compiling it as usual, when it doesn't
  // compile.
  internal static (ProgramNode? Program, IReadOnlyDictionary<Expression, TypeSymbol>? Types,
    IReadOnlyList<Diagnostic> Warnings, IReadOnlyList<Diagnostic>? Diagnostics) CheckProgram(string source,
      string? path)
  {
    var (program, checker, _, warnings, diagnostics) = CheckProgramWithChecker(source, path);
    return (program, checker?.ExpressionTypes, warnings, diagnostics);
  }

  // What the native backend needs to know of the program, and of the
  // standard library's Fors-written functions it may compile in.
  private static NativeInputs NativeInputsFor(TypeChecker checker, IReadOnlyList<TypeChecker> modules,
    string? projectFolder)
  {
    var standard = LazyNativeStandard.Value;
    var types = new Dictionary<Expression, TypeSymbol>(ReferenceEqualityComparer.Instance);
    var declared = new Dictionary<Span, TypeSymbol>();
    var signatures = new Dictionary<FunctionDeclaration, FunctionTypeSymbol>(ReferenceEqualityComparer.Instance);
    var localSignatures =
      new Dictionary<FunctionDeclaration, FunctionTypeSymbol>(ReferenceEqualityComparer.Instance);
    var natives = new Dictionary<CallExpression, NativeFunctionDeclaration>(ReferenceEqualityComparer.Instance);
    var traitTargets = new Dictionary<Expression, TraitTarget>(ReferenceEqualityComparer.Instance);
    var functionTargets = new Dictionary<CallExpression, FunctionDeclaration>(ReferenceEqualityComparer.Instance);
    var useDefinitions = new Dictionary<Span, Span>();
    var handOrders = new Dictionary<object, FunctionDeclaration>(ReferenceEqualityComparer.Instance);
    var nativeValues = new Dictionary<Expression, NativeFunctionDeclaration>(ReferenceEqualityComparer.Instance);
    var genericValues = new Dictionary<Expression, FunctionDeclaration>(ReferenceEqualityComparer.Instance);
    foreach (var source in standard.Checkers.Concat(modules).Append(checker))
    {
      foreach (var (call, target) in source.FunctionTargets)
      {
        functionTargets[call] = target;
      }

      foreach (var (use, definition) in source.UseDefinitions)
      {
        useDefinitions[use] = definition;
      }

      foreach (var (expression, type) in source.ExpressionTypes)
      {
        types[expression] = type;
      }

      foreach (var (span, type) in source.DeclaredTypes)
      {
        declared[span] = type;
      }

      foreach (var (function, signature) in source.FunctionSignatures)
      {
        signatures[function] = signature;
      }

      foreach (var (function, signature) in source.LocalFunctionSignatures)
      {
        localSignatures[function] = signature;
      }

      foreach (var (call, target) in source.NativeTargets)
      {
        natives[call] = target;
      }

      foreach (var (expression, target) in source.TraitTargets)
      {
        traitTargets[expression] = target;
      }

      foreach (var (declaration, compare) in source.HandOrderFunctions)
      {
        handOrders[declaration] = compare;
      }

      foreach (var (expression, native) in source.NativeValues)
      {
        nativeValues[expression] = native;
      }

      foreach (var (expression, function) in source.GenericFunctionValues)
      {
        genericValues[expression] = function;
      }
    }

    return new NativeInputs(types, declared, signatures, natives, standard.Bodies, standard.Modules, standard.Siblings,
      standard.Standard, traitTargets, checker.Traits, functionTargets, useDefinitions,
      [.. modules.Select(m => m.Program)], projectFolder, handOrders, nativeValues,
      genericValues, localSignatures);
  }

  private sealed record NativeStandard(
    IReadOnlyList<TypeChecker> Checkers,
    IReadOnlyDictionary<NativeFunctionDeclaration, FunctionDeclaration> Bodies,
    IReadOnlyDictionary<NativeFunctionDeclaration, string?> Modules,
    IReadOnlyDictionary<FunctionDeclaration, IReadOnlyDictionary<string, FunctionDeclaration>> Siblings,
    IReadOnlyDictionary<(string? Module, string Name), FunctionDeclaration> Standard);

  private static readonly Lazy<NativeStandard> LazyNativeStandard = new(CheckStandardForNative);

  // The standard library's files of Fors-written functions, each checked
  // once with its expressions' types recorded, which the native backend
  // compiles them with.
  private static NativeStandard CheckStandardForNative()
  {
    var checkers = new List<TypeChecker>();
    foreach (var file in StandardLibrary.FunctionFiles)
    {
      var checker = new TypeChecker(file.Program, NativeDeclarations, new DiagnosticBag(), library: true,
        preludeEnums: PreludeEnums, prelude: PreludeProgram) { RecordTypes = true, FirstOrdinal = 600_000_000 };
      checker.Check();
      checkers.Add(checker);
    }

    var bodies = new Dictionary<NativeFunctionDeclaration, FunctionDeclaration>(ReferenceEqualityComparer.Instance);
    var siblings = new Dictionary<FunctionDeclaration, IReadOnlyDictionary<string, FunctionDeclaration>>(
      ReferenceEqualityComparer.Instance);
    foreach (var group in StandardLibrary.Functions.GroupBy(f => f.Module))
    {
      var byName = group.GroupBy(f => f.Declaration.Name).ToDictionary(g => g.Key, g => g.First().Declaration);
      foreach (var function in group)
      {
        bodies[function.View] = function.Declaration;
        siblings[function.Declaration] = byName;
      }
    }

    var modules = new Dictionary<NativeFunctionDeclaration, string?>(ReferenceEqualityComparer.Instance);
    foreach (var ((module, _), declarations) in StandardLibrary.NativeDeclarations)
    {
      foreach (var declaration in declarations)
      {
        modules[declaration] = module;
      }
    }

    var standard = StandardLibrary.Functions.GroupBy(f => (f.Module, f.Declaration.Name))
      .ToDictionary(g => g.Key, g => g.First().Declaration);
    return new NativeStandard(checkers, bodies, modules, siblings, standard);
  }

  // As CheckProgram, with the checker that checked it, for what else it
  // found (each name's declared type, each function's signature).
  private static (ProgramNode? Program, TypeChecker? Checker, IReadOnlyList<TypeChecker> Modules,
    IReadOnlyList<Diagnostic> Warnings, IReadOnlyList<Diagnostic>? Diagnostics) CheckProgramWithChecker(string source,
      string? path, Action<IReadOnlyList<LoadedModule>, ProgramNode>? onLoaded = null,
      Action<Bytecode.Chunk>? traced = null)
  {
    ProgramNode? program = null;
    TypeChecker? programChecker = null;
    var modules = new List<TypeChecker>();
    if (!TryCompile(source, SourceKind.Program, path, null, out var chunk, out var diagnostics, out var warnings,
          trace: traced is not null,
          onChecked: (checkedProgram, checker) => (program, programChecker) = (checkedProgram, checker),
          onModuleChecked: modules.Add, onLoaded: onLoaded))
    {
      return (null, null, [], warnings, diagnostics);
    }

    traced?.Invoke(chunk);

    // what the program asked a module for, with a cache, went into a fork
    // of it (see TypeChecker.ForkWrites), which is what gets compiled
    var forks = new Dictionary<TypeChecker, TypeChecker>(programChecker!.Forks, ReferenceEqualityComparer.Instance);
    return (program, programChecker, [.. modules.Select(m => forks.GetValueOrDefault(m, m))], warnings, null);
  }
}
