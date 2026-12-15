using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Fors.Bytecode;
using Fors.Checking;
using Fors.Compiling;
using Fors.Lexing;
using Fors.Parsing;
using Fors.Runtime;
using Fors.Syntax;

namespace Fors;

public static partial class Pipeline
{
  private static readonly Lazy<StandardLibrary> LazyStandardLibrary = new(LoadStandardLibrary);

  private static StandardLibrary StandardLibrary => LazyStandardLibrary.Value;

  // The pub names of each standard module written in Fors, by its path.
  internal static IReadOnlyDictionary<string, IReadOnlyList<string>> StandardModuleNames => StandardLibrary.ModuleNames;

  public static IReadOnlyList<BuiltinInfo> Builtins => StandardLibrary.Builtins;

  public static IReadOnlyList<ModuleInfo> Modules => StandardLibrary.Modules;

  public static readonly IReadOnlyList<string> Keywords = [.. Lexer.Keywords.Keys];

  // The folder the running program is installed in. Started through a link
  // (`fors` in a bin folder on the PATH, pointing at a build), the folder of
  // the file the link points to: .NET's AppContext.BaseDirectory follows
  // links on Linux, but on Windows it is the link's own folder, where
  // neither Std nor anything else of the build is. Declared before
  // StandardLibraryFolder, which reads it as the class is set up.
  public static string InstallationFolder { get; } =
    InstallationFolderOf(Environment.ProcessPath, AppContext.BaseDirectory);

  // Where the standard library's declaration files are, next to the binary
  // that uses them, wherever it is installed: the one place that decides it,
  // as GOROOT does for Go.
  public static string StandardLibraryFolder { get; } = Path.Combine(InstallationFolder, "Std");

  // A link is followed only when the program is its own executable (an
  // apphost or a native build, in the base folder). Started as
  // `dotnet Fors.Cli.dll`, the process is dotnet, whose links (Fedora's
  // /usr/bin/dotnet is one) say nothing about where Fors is.
  internal static string InstallationFolderOf(string? processPath, string baseDirectory)
  {
    if (processPath is null || !SameFolder(Path.GetDirectoryName(processPath), baseDirectory))
    {
      return baseDirectory;
    }

    try
    {
      return File.ResolveLinkTarget(processPath, returnFinalTarget: true) is { } target
        ? Path.GetDirectoryName(target.FullName) ?? baseDirectory
        : baseDirectory;
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
      return baseDirectory;
    }
  }

  private static bool SameFolder(string? a, string b) =>
    a is not null && string.Equals(
      Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
      Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
      OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

  // Whether a module is the standard library's own, which programs can't use
  // (std.system), so editors leave it out of what they offer a program.
  public static bool IsStandardLibraryOnly(string modulePath) =>
    modulePath == Runtime.Modules.System || modulePath.StartsWith(Runtime.Modules.System + ".", StringComparison.Ordinal);

  // Whether a file belongs to the standard library, so it can be checked as
  // one (SourceKind.StandardLibrary).
  public static bool IsStandardLibraryFile(string path)
  {
    string full;
    try
    {
      full = Path.GetFullPath(path);
    }
    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
    {
      return false;
    }

    var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(StandardLibraryFolder)) +
                 Path.DirectorySeparatorChar;
    // Windows and macOS file systems ignore case by default.
    var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
      ? StringComparison.OrdinalIgnoreCase
      : StringComparison.Ordinal;
    return full.StartsWith(folder, comparison) &&
           string.Equals(Path.GetExtension(full), ".fors", comparison);
  }

  internal static IReadOnlyDictionary<(string? Module, string Name), IReadOnlyList<NativeFunctionDeclaration>>
    NativeDeclarations => StandardLibrary.NativeDeclarations;

  internal static IReadOnlyList<EnumDeclaration> PreludeEnums => StandardLibrary.Enums;

  // The prelude file's declarations, for its traits and their impls.
  internal static ProgramNode? PreludeProgram => StandardLibrary.Prelude?.Parsed.Program;

  // The prelude's traits' functions (`zero`), which the compiler knows by
  // name only to stay quiet where the checker couldn't resolve one.
  private static IReadOnlyList<string> PreludeTraitFunctions =>
    [.. PreludeProgram?.Traits.SelectMany(t => t.Functions).Select(f => f.Name) ?? []];

  private static readonly Lazy<StandardResolutions> LazyStandardResolutions = new(ResolveStandardFunctions);

  // What the standard library's Fors-written functions' trait calls and
  // Result operators resolve to, which the compiler needs when it compiles
  // one into a program: found by checking their files once.
  internal static StandardResolutions StandardResolutions => LazyStandardResolutions.Value;

  private static StandardResolutions ResolveStandardFunctions()
  {
    var targets = new Dictionary<Expression, TraitTarget>(ReferenceEqualityComparer.Instance);
    var dictionaries = new Dictionary<CallExpression, IReadOnlyList<DictionarySource>>(ReferenceEqualityComparer.Instance);
    var resultOperators = new Dictionary<Expression, bool>(ReferenceEqualityComparer.Instance);
    var rangeLists = new HashSet<Expression>(ReferenceEqualityComparer.Instance);
    foreach (var file in StandardLibrary.FunctionFiles)
    {
      var checker = new TypeChecker(file.Program, NativeDeclarations, new DiagnosticBag(), library: true,
        preludeEnums: PreludeEnums, prelude: PreludeProgram);
      checker.Check();
      foreach (var (expression, target) in checker.TraitTargets)
      {
        targets[expression] = target;
      }

      foreach (var (call, sources) in checker.TraitDictionaries)
      {
        dictionaries[call] = sources;
      }

      foreach (var (expression, wrap) in checker.ResultOperators)
      {
        resultOperators[expression] = wrap;
      }

      rangeLists.UnionWith(checker.RangeLists);
    }

    return new StandardResolutions(targets, dictionaries, resultOperators, rangeLists);
  }

  private static IReadOnlyList<string> StandardModulePaths =>
    [.. StandardLibrary.Modules.Where(m => !m.IsNamespace).Select(m => m.Path)];

  // file is the module file the source comes from, stamped into every
  // position; null for the file being compiled.
  public static ParseResult Parse(string source, string? file = null)
  {
    var diagnostics = new DiagnosticBag();
    var lexer = new Lexer(source, diagnostics, file);
    var lexerResult = lexer.Tokenize();
    var tokens = Terminators.Insert(lexerResult.Tokens);
    var program = new Parser(tokens, diagnostics).Parse();
    return new ParseResult(tokens,
      lexerResult.Comments,
      program,
      [
        .. diagnostics.OrderBy(d => d.Span.Start.Index)
      ]);
  }

  // Runs the type checker for what it learns about the file's names, even
  // when the file has parse errors, since a file being edited usually has
  // some. Its diagnostics are dropped: Compile and Run report them.
  // path and readFile find the file's own modules, as for Compile; a
  // module that doesn't parse is still checked as far as it goes.
  public static AnalysisResult Analyze(string source, string? path = null, Func<string, string?>? readFile = null)
  {
    try
    {
      return AnalyzeInner(source, path, readFile);
    }
    catch (InsufficientExecutionStackException)
    {
      // Nothing to say about a file too deep for this thread's stack.
      return AnalyzeInner("", null, null);
    }
  }

  private static AnalysisResult AnalyzeInner(string source, string? path, Func<string, string?>? readFile)
  {
    var parsed = ExpandNamespaceUses(Parse(source), RootOf(path));
    var loaded = LoadModules(parsed, path, readFile);
    parsed = ExpandEmbeds(loaded.Main ?? parsed, loaded.Modules);
    var types = new Dictionary<string, ModuleTypes>();
    foreach (var module in loaded.Modules)
    {
      var moduleChecker = new TypeChecker(module.Parsed.Program, NativeDeclarations, new DiagnosticBag(),
        library: IsStandardLibraryFile(module.File), imports: types, preludeEnums: PreludeEnums, prelude: PreludeProgram);
      moduleChecker.Check();
      types[module.Path] = moduleChecker.Exports();
    }

    var checker = new TypeChecker(parsed.Program, NativeDeclarations, new DiagnosticBag(), imports: types,
      preludeEnums: PreludeEnums, prelude: PreludeProgram);
    checker.Check();
    return Describe(source, parsed, checker, loaded.Modules, loaded.Modules, types);
  }

  // A project file's names, for the editor: Project and its fields, from
  // the standard library's declaration, checked as ReadProject checks them.
  public static AnalysisResult AnalyzeProject(string source)
  {
    var parsed = Parse(source);
    var program = new ProgramNode([], [], [], parsed.Program.Statements)
    {
      Structs = [.. StandardLibrary.Structs.Values],
    };
    var checker = new TypeChecker(program, NativeDeclarations, new DiagnosticBag(), preludeEnums: PreludeEnums, prelude: PreludeProgram);
    checker.Check();

    // The files the structs are declared in, to describe them from.
    var files = new List<LoadedModule>();
    foreach (var file in StandardLibrary.Structs.Values.Select(d => d.Span.Start.File).OfType<string>().Distinct())
    {
      try
      {
        var text = File.ReadAllText(file);
        files.Add(new LoadedModule("", file, text, Parse(text, file)));
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        // described without its text
      }
    }

    return Describe(source, parsed, checker, [], files, new Dictionary<string, ModuleTypes>());
  }

  // What the checker learned, as the editor wants it. modules are the
  // file's own modules; files every other file a name may be declared in,
  // to describe it from that file's text.
  private static AnalysisResult Describe(string source, ParseResult parsed, TypeChecker checker,
    IReadOnlyList<LoadedModule> modules, IReadOnlyList<LoadedModule> files,
    Dictionary<string, ModuleTypes> types)
  {
    // A name declared in a module is described from that module's text.
    var byFile = files.ToDictionary(m => m.File, m => m);
    var mainFile = new LoadedModule("", "", source, parsed);
    LoadedModule FileOf(Span span) =>
      span.Start.File is { } file && byFile.TryGetValue(file, out var found) ? found
      : span.Start.File is not null && span.Start.File == StandardLibrary.Prelude?.File ? StandardLibrary.Prelude
      : mainFile;

    // At a call to a generic function, hover shows the types this call gave
    // it, as for natives; everywhere else the declaration as written.
    var genericCalls = checker.FunctionCalls
      .Where(c => c.Function.TypeParameters.Count > 0)
      .ToDictionary(c => c.Span);

    // At a call to a trait's function, hover shows it for the type of this
    // call, and which impl it goes to.
    var traitCalls = checker.TraitCalls
      .GroupBy(c => c.Span)
      .ToDictionary(g => g.Key, g => g.Last());

    return new AnalysisResult(
    [
      .. checker.Symbols.Select(s => new SymbolInfo(
        s.Span,
        s.Name,
        s.Kind,
        s.Mutable,
        s.Type.ToString(),
        s.Definition,
        genericCalls.TryGetValue(s.Span, out var call)
          ? InstantiatedSignature(call.Function.Name, call.Function.TypeParameters, call.Function.Parameters,
            call.Signature, call.Bindings).Label
          : traitCalls.TryGetValue(s.Span, out var traitCall)
            ? TraitCallSignature(traitCall).Label
            : Detail(s, FileOf(s.Definition).Source, FileOf(s.Definition).Parsed.Program),
        traitCalls.TryGetValue(s.Span, out var documentedCall)
          ? TraitCallDocumentation(documentedCall, SymbolDocumentation(s, FileOf(s.Definition).Parsed), FileOf)
          : SymbolDocumentation(s, FileOf(s.Definition).Parsed)))
    ],
    [
      .. checker.NativeCalls.Select(c => new NativeCallInfo(
        c.Span,
        NativeCallDetail(c),
        StandardLibrary.NativeDocumentation.GetValueOrDefault(c.Declaration, "")))
    ],
    [
      .. checker.NativeCallSites.Select(CallSite),
      .. checker.FunctionCallSites.Select(s =>
        FunctionCallSite(s, FileOf(s.Function.Span).Source, FileOf(s.Function.Span).Parsed.Comments)),
      .. checker.TraitCalls.Select(c =>
      {
        var (label, parameters) = TraitCallSignature(c);
        var file = FileOf(c.Function.Span).Parsed;
        return new CallSite(c.Span, [new CallSignature(label, parameters,
          TraitFunctionDocumentation(c.Function, file))], 0);
      })
    ],
    [
      .. checker.Stages
        .Where(s => s.Type != TypeSymbol.Unknown)
        .Select(s => new StageInfo(s.End, s.Type.ToString()))
    ],
    [
      .. checker.Locals.Select(l => new LocalInfo(l.Name, l.Kind, l.Type.ToString(),
        l.Function is { } local
          ? FileOf(local.Span).Source[local.Span.Start.Index..Math.Max(local.Span.Start.Index, local.Body.Span.Start.Index)]
            .TrimEnd()
          : $"{(l.Mutable ? "mut " : "")}{l.Name}: {l.Type}", l.Definition, l.Visible))
    ])
    {
      Structs =
      [
        .. checker.Structs.Select(st => new StructInfo(st.Name,
          [.. st.Fields.Select(f => new FieldInfo(f.Name, f.Type.ToString(), $"{f.Name}: {f.Type}"))]))
      ],
      ModuleMembers = [.. ModuleMembers(parsed.Program, types, FileOf)],
      Matches = [.. checker.MatchSites.Select(m => new MatchInfo(m.Span, m.Bodies, m.Missing))],
      Cases =
      [
        .. checker.CaseNames.Select(c => new CaseInfo(c.Name, CaseDetail(c.Info, c.Info.Enum.Generic),
          CaseDocumentation(c.Info, FileOf(c.Info.Declaration.Span).Parsed))
        {
          Values = c.Info.Declaration.ValueNames is { } names
            ? [.. names.Select((n, i) => new FieldInfo(n.Text, $"{c.Info.Types[i]}", $"{n.Text}: {c.Info.Types[i]}"))]
            : [],
        })
      ],
      TypeAliases =
      [
        .. checker.TypeAliasNames.Where(a => !a.Name.Contains('.')).Select(a => new EnumInfo(a.Name,
          FileOf(a.Definition.Declaration.Span).Source[a.Definition.Declaration.Span.Start.Index..
            a.Definition.Declaration.Span.End.Index],
          DocumentationComments.Above(FileOf(a.Definition.Declaration.Span).Parsed.Comments,
            a.Definition.Declaration.Span.Start.Line)))
      ],
      Enums =
      [
        .. checker.EnumNames.Select(e => new EnumInfo(e.Name,
          EnumText(e.Definition.Declaration, FileOf(e.Definition.Declaration.Span).Source),
          DocumentationComments.Above(FileOf(e.Definition.Declaration.Span).Parsed.Comments,
            e.Definition.Declaration.Span.Start.Line)))
      ],
      Outline = Outline(source, parsed.Program, checker.Symbols),
      Highlights = Highlights(source, parsed, checker, modules.Select(m => m.Path)),
      Implementations =
      [
        .. checker.FileImpls.Select(info => new ImplementationInfo(info.Trait.Declaration.NameSpan,
          info.Declaration.Type.Span,
          info.Trait.Declaration.Functions.Where(f => f.Name != "").DistinctBy(f => f.Name)
            .ToDictionary(f => f.Name, f => f.NameSpan),
          info.Trait.Functions.Select(f => (f.Name, Function: TypeChecker.ImplFunction(info, f.Name)))
            .Where(f => f.Function is not null)
            .ToDictionary(f => f.Name, f => f.Function!.NameSpan)))
      ],
      ImplCalls =
      [
        .. checker.TraitCalls
          .Where(c => c.Impl is not null)
          .Select(c => (c.Span, Function: c.Impl!.Functions.FirstOrDefault(f => f.Name == c.Function.Name)
                                         ?? c.Function.Default))
          .Where(c => c.Function is not null)
          .Select(c => new ImplCallInfo(c.Span, c.Function!.NameSpan))
      ],
      Traits =
      [
        .. checker.TraitNames.Select(t => new TraitInfo(t.Name,
          FileOf(t.Trait.Declaration.Span).Source[t.Trait.Declaration.Span.Start.Index..t.Trait.Declaration.Span.End.Index],
          DocumentationComments.Above(FileOf(t.Trait.Declaration.Span).Parsed.Comments,
            t.Trait.Declaration.Span.Start.Line)))
      ],
      TraitFunctions =
      [
        .. checker.TraitFunctionNames.Select(f => new TraitMemberInfo(f.Name,
          Text(FileOf(f.Function.Span).Source, f.Function.Span),
          TraitFunctionDocumentation(f.Function, FileOf(f.Function.Span).Parsed)))
      ],
      FileModules = FileModules(modules),
      BindHints =
      [
        .. checker.Binds
          .Where(b => !b.Obvious && b.Type != TypeSymbol.Unknown && b.NameEnd.File is null)
          .DistinctBy(b => b.NameEnd.Index)
          .Select(b => new BindHint(b.NameEnd, b.Type.ToString(), b.ValueEnd))
      ],
    };
  }

  // The program's own modules and their folders; standard modules the file
  // loaded are already in Pipeline.Modules, so they aren't listed again.
  private static IReadOnlyList<ModuleInfo> FileModules(IReadOnlyList<LoadedModule> loaded)
  {
    var modules = loaded.Where(m => !IsStandardLibraryFile(m.File)).ToList();
    var result = modules
      .Select(m => new ModuleInfo(m.Path, false, DocumentationComments.Header(m.Parsed.Comments, m.Parsed.Tokens),
        m.File))
      .ToList();
    var namespaces = modules
      .SelectMany(m => m.Path.Split('.') is var parts ? Enumerable.Range(1, parts.Length - 1)
        .Select(i => string.Join('.', parts[..i])) : [])
      .Distinct()
      .Where(path => result.All(m => m.Path != path))
      .Select(path => new ModuleInfo(path, true, "", null))
      .ToList();
    return [.. result.Concat(namespaces).OrderBy(m => m.Path, StringComparer.Ordinal)];
  }

  // A function's, struct's or enum's comments above it; a field's or case's
  // above its own line, when it has one.
  private static string SymbolDocumentation(CheckedSymbol symbol, ParseResult file)
  {
    if (symbol.Function is { } function)
    {
      return DocumentationComments.Above(file.Comments, function.Span.Start.Line);
    }

    if (symbol.Kind == SymbolKind.Enum
        && file.Program.Enums.FirstOrDefault(e => e.NameSpan == symbol.Definition) is { } declaration)
    {
      return DocumentationComments.Above(file.Comments, declaration.Span.Start.Line);
    }

    if (symbol.Kind == SymbolKind.Struct
        && file.Program.Structs.FirstOrDefault(s => s.NameSpan == symbol.Definition) is { } structDeclaration)
    {
      return DocumentationComments.Above(file.Comments, structDeclaration.Span.Start.Line);
    }

    if (symbol.Kind == SymbolKind.TypeAlias
        && file.Program.TypeAliases.FirstOrDefault(a => a.NameSpan == symbol.Definition) is { } aliasDeclaration)
    {
      return DocumentationComments.Above(file.Comments, aliasDeclaration.Span.Start.Line);
    }

    if (symbol.Kind == SymbolKind.Trait
        && file.Program.Traits.FirstOrDefault(t => t.NameSpan == symbol.Definition) is { } traitDeclaration)
    {
      return DocumentationComments.Above(file.Comments, traitDeclaration.Span.Start.Line);
    }

    // A trait's function on its own line is documented by the comments above it.
    if (file.Program.Traits.SelectMany(t => t.Functions.Select(f => (Trait: t, Function: f)))
          .FirstOrDefault(p => p.Function.NameSpan == symbol.Definition) is { Trait: { } traitOwner, Function: { } member }
        && member.NameSpan.Start.Line != traitOwner.Span.Start.Line)
    {
      return DocumentationComments.AboveAlone(file.Comments, file.Tokens, member.NameSpan.Start.Line);
    }

    // A field on its own line is documented by the comments above it.
    if (symbol.Kind == SymbolKind.Field
        && file.Program.Structs.SelectMany(s => s.Fields.Select(f => (Struct: s, Field: f)))
          .FirstOrDefault(p => p.Field.NameSpan == symbol.Definition) is { Struct: { } owner, Field: { } field }
        && field.NameSpan.Start.Line != owner.Span.Start.Line)
    {
      return DocumentationComments.AboveAlone(file.Comments, file.Tokens, field.NameSpan.Start.Line);
    }

    if (symbol.Kind == SymbolKind.Case && symbol.Type is EnumTypeSymbol enumType
        && enumType.Definition.Cases.FirstOrDefault(c => c.Name == symbol.Name) is { } info)
    {
      return CaseDocumentation(info, file);
    }

    return "";
  }

  private static string CaseDocumentation(EnumCaseInfo info, ParseResult file) =>
    info.Declaration.NameSpan.Start.Line == info.Enum.Declaration.Span.Start.Line
      ? ""
      : DocumentationComments.AboveAlone(file.Comments, file.Tokens, info.Declaration.NameSpan.Start.Line);

  // `Circle(int): Shape`, `Ok(int): Result[int, string]`, `Red: Color`: the
  // case's values' types and the type it gives.
  private static string CaseDetail(EnumCaseInfo info, EnumTypeSymbol type)
  {
    var values = type.ValueTypes(info);
    var names = info.Declaration.ValueNames;
    return values.Count == 0
      ? $"{info.Name}: {type}"
      : $"{info.Name}({string.Join(", ", values.Select((v, i) => names is null ? $"{v}" : $"{names[i].Text}: {v}"))}): {type}";
  }

  private static string EnumText(EnumDeclaration declaration, string source) =>
    source[declaration.Span.Start.Index..declaration.Span.End.Index];

  // The pub names of each module the file uses whole, under the name it
  // uses for it, and of each standard module written as a module that it
  // names, under its full path (`std.time.dates.`, also in a `use` being
  // typed).
  // The pub names of each module the file uses: under the name it reaches
  // a module by, and, for a module it only takes names from (`use
  // common.{…}`), with no prefix, so completion in the list finds them.
  private static IEnumerable<ModuleMemberInfo> ModuleMembers(ProgramNode program,
    IReadOnlyDictionary<string, ModuleTypes> types, Func<Span, LoadedModule> fileOf)
  {
    var prefixes = program.Uses
      .Where(u => u.Items is null && u.Path.Count > 0)
      .Select(u => (Path: string.Join('.', u.Path.Select(p => p.Text)), Prefix: (u.Alias ?? u.Path[^1]).Text))
      .Concat(types.Keys
        .Where(k => k.StartsWith($"{Runtime.Modules.Root}.", StringComparison.Ordinal))
        .Select(k => (Path: k, Prefix: k)))
      .DistinctBy(p => p.Prefix)
      .ToList();
    var listed = program.Uses
      .Where(u => u.Items is not null && u.Path.Count > 0)
      .Select(u => string.Join('.', u.Path.Select(p => p.Text)))
      .Where(path => prefixes.All(p => p.Path != path))
      .Distinct()
      .Select(path => (Path: path, Prefix: ""));
    foreach (var (path, prefix) in prefixes.Concat(listed))
    {
      foreach (var member in ModuleMembersOf(path, prefix, types, fileOf))
      {
        yield return member with { Module = path };
      }
    }
  }

  private static IEnumerable<ModuleMemberInfo> ModuleMembersOf(string path, string prefix,
    IReadOnlyDictionary<string, ModuleTypes> types, Func<Span, LoadedModule> fileOf)
  {
    {
      if (!types.TryGetValue(path, out var module))
      {
        yield break;
      }

      foreach (var (name, variable) in module.Members)
      {
        var file = variable.Definition is { } definition ? fileOf(definition) : null;
        if (variable.Function is { } function && file is not null)
        {
          var start = function.Span.Start.Index;
          var end = Math.Max(start, function.Body.Span.Start.Index);
          yield return new ModuleMemberInfo(prefix, name, SymbolKind.Function, file.Source[start..end].TrimEnd(),
            DocumentationComments.Above(file.Parsed.Comments, function.Span.Start.Line));
        }
        else if (variable.TraitFunction is { } traitFunction && file is not null)
        {
          var declaration = traitFunction.Trait.Declaration.Functions.First(f => f.Name == name);
          yield return new ModuleMemberInfo(prefix, name, SymbolKind.Function,
            file.Source[declaration.Span.Start.Index..declaration.Span.End.Index],
            TraitFunctionDocumentation(declaration, file.Parsed));
        }
        else
        {
          yield return new ModuleMemberInfo(prefix, name, variable.Kind, $"{name}: {variable.Type}", "");
        }
      }

      foreach (var (name, trait) in module.Traits)
      {
        var file = fileOf(trait.Declaration.Span);
        var span = trait.Declaration.Span;
        yield return new ModuleMemberInfo(prefix, name, SymbolKind.Trait, file.Source[span.Start.Index..span.End.Index],
          DocumentationComments.Above(file.Parsed.Comments, span.Start.Line));
      }

      foreach (var (name, definition) in module.TypeAliases)
      {
        var file = fileOf(definition.Declaration.Span);
        var span = definition.Declaration.Span;
        yield return new ModuleMemberInfo(prefix, name, SymbolKind.TypeAlias,
          file.Source[span.Start.Index..span.End.Index],
          DocumentationComments.Above(file.Parsed.Comments, span.Start.Line));
      }

      foreach (var (name, definition) in module.Structs)
      {
        var file = fileOf(definition.Declaration.Span);
        var span = definition.Declaration.Span;
        yield return new ModuleMemberInfo(prefix, name, SymbolKind.Struct,
          file.Source[span.Start.Index..span.End.Index],
          DocumentationComments.Above(file.Parsed.Comments, span.Start.Line));
      }

      foreach (var (name, definition) in module.Enums)
      {
        var file = fileOf(definition.Declaration.Span);
        var span = definition.Declaration.Span;
        yield return new ModuleMemberInfo(prefix, name, SymbolKind.Enum, EnumText(definition.Declaration, file.Source),
          DocumentationComments.Above(file.Parsed.Comments, span.Start.Line));
        foreach (var info in definition.Cases.Where(c => c.Name != ""))
        {
          yield return new ModuleMemberInfo(prefix, info.Name, SymbolKind.Case, CaseDetail(info, definition.Generic),
            CaseDocumentation(info, file.Parsed));
        }
      }
    }
  }

  // Each shape with what the arguments so far give its type parameters; the
  // active one is the shape the first argument picks, as the checker does.
  private static CallSite CallSite(CheckedNativeCallSite site)
  {
    var signatures = site.Shapes.Select((shape, i) =>
    {
      var bindings = new Dictionary<string, TypeSymbol>();
      for (var a = 0; a < site.ArgumentTypes.Count && a < shape.Parameters.Count; a++)
      {
        TypeChecker.Unify(shape.Parameters[a], site.ArgumentTypes[a], bindings);
      }

      var declaration = site.Declarations[i];
      var (label, parameters) = InstantiatedSignature(declaration.Name, declaration.TypeParameters,
        declaration.Parameters, shape, bindings);
      return new CallSignature(label, parameters,
        StandardLibrary.NativeDocumentation.GetValueOrDefault(declaration, ""));
    });

    return new CallSite(site.Span, [.. signatures], Math.Max(0, TypeChecker.PickShape(site.Shapes, site.ArgumentTypes)));
  }

  // A program's own function has one shape, with the comments above it as
  // documentation. A generic one is written out with what the arguments so
  // far give its type parameters, as natives are; any other is its
  // declaration as written up to the body, each parameter where its
  // `name: type` sits.
  // A trait's function with what the call gave its Self (`fn show(value:
  // Pos): string`), or as declared while that isn't known.
  private static (string Label, IReadOnlyList<(int Start, int End)> Parameters) TraitCallSignature(
    CheckedTraitCall call)
  {
    var bindings = new Dictionary<string, TypeSymbol>(call.Bindings);
    if (!bindings.TryGetValue("Self", out var self) || self == TypeSymbol.Unknown)
    {
      bindings["Self"] = new TypeParameterSymbol("Self");
    }

    return InstantiatedSignature(call.Function.Name, [], call.Function.Parameters, call.Signature, bindings);
  }

  // A trait's function's comments, and for a call the impl it goes to.
  private static string TraitCallDocumentation(CheckedTraitCall call, string documentation,
    Func<Span, LoadedModule> fileOf)
  {
    if (call.Impl is not { } impl)
    {
      return documentation;
    }

    var source = fileOf(impl.Span).Source;
    var from = $"From `impl {Text(source, impl.Trait.Span)} for {Text(source, impl.Type.Span)}`.";
    return documentation == "" ? from : $"{documentation}\n\n{from}";
  }

  private static string TraitFunctionDocumentation(TraitFunction function, ParseResult file) =>
    file.Program.Traits.FirstOrDefault(t => t.Functions.Contains(function)) is { } trait
    && function.NameSpan.Start.Line != trait.Span.Start.Line
      ? DocumentationComments.AboveAlone(file.Comments, file.Tokens, function.NameSpan.Start.Line)
      : "";

  private static CallSite FunctionCallSite(CheckedFunctionCallSite site, string source, IReadOnlyList<Token> comments)
  {
    var function = site.Function;
    var documentation = DocumentationComments.Above(comments, function.Span.Start.Line);
    if (function.TypeParameters.Count > 0)
    {
      var bindings = new Dictionary<string, TypeSymbol>();
      for (var a = 0; a < site.ArgumentTypes.Count && a < site.Signature.Parameters.Count; a++)
      {
        TypeChecker.Unify(site.Signature.Parameters[a], site.ArgumentTypes[a], bindings);
      }

      var (instantiated, positions) = InstantiatedSignature(function.Name, function.TypeParameters,
        function.Parameters, site.Signature, bindings);
      return new CallSite(site.Span, [new CallSignature(instantiated, positions, documentation)], 0);
    }

    var start = function.Span.Start.Index;
    var end = Math.Max(start, function.Body.Span.Start.Index);
    var label = source[start..end].TrimEnd();
    var parameters = function.Parameters
      .Select(p => (p.Span.Start.Index - start, p.Span.End.Index - start))
      .Where(p => p.Item2 <= label.Length)
      .ToList();
    return new CallSite(site.Span, [new CallSignature(label, parameters, documentation)], 0);
  }

  // The shape a call used, with the types its arguments gave the type
  // parameters: `fn print(value: string): none` rather than
  // `fn print[T](value: T): none`. A type parameter nothing pinned down
  // keeps its name and stays in the list after the function's name.
  private static string NativeCallDetail(CheckedNativeCall call) =>
    InstantiatedSignature(call.Declaration.Name, call.Declaration.TypeParameters, call.Declaration.Parameters,
      call.Shape, call.Bindings).Label;

  // A shape written out with the types its type parameters are bound to,
  // and where each parameter sits in the text. A type parameter with no
  // binding keeps its name and is listed after the function's name.
  private static (string Label, IReadOnlyList<(int Start, int End)> Parameters) InstantiatedSignature(
    string name, IReadOnlyList<TypeParameter> typeParameters, IReadOnlyList<ParameterDeclaration> declared,
    FunctionTypeSymbol shape, IReadOnlyDictionary<string, TypeSymbol> found)
  {
    var bindings = new Dictionary<string, TypeSymbol>(found);
    var unbound = typeParameters.Select(t => t.Name).Distinct().Where(n => !bindings.ContainsKey(n)).ToList();
    foreach (var typeParameter in unbound)
    {
      bindings[typeParameter] = new TypeParameterSymbol(typeParameter);
    }

    var label = new System.Text.StringBuilder($"fn {name}");
    if (unbound.Count > 0)
    {
      // with their traits, as written: [T: Ordered]
      label.Append($"[{string.Join(", ", unbound.Select(n => typeParameters.First(t => t.Name == n) is
        { Constraints.Count: > 0 } constrained
        ? $"{n}: {string.Join(" + ", constrained.Constraints.Select(c => c.Name))}"
        : n))}]");
    }

    label.Append('(');
    var parameters = new List<(int Start, int End)>();
    for (var i = 0; i < declared.Count; i++)
    {
      if (i > 0)
      {
        label.Append(", ");
      }

      var start = label.Length;
      label.Append($"{declared[i].Name}: {TypeSymbol.Substitute(shape.Parameters[i], bindings)}");
      parameters.Add((start, label.Length));
    }

    label.Append($"): {TypeSymbol.Substitute(shape.ReturnType, bindings)}");
    return (label.ToString(), parameters);
  }

  // A function shows its declaration up to the body, as written; anything
  // else its name and type, with mut for a variable that can change.
  private static string Detail(CheckedSymbol symbol, string source, ProgramNode program)
  {
    // A struct shows its declaration, a field `x: int` as any name does. A
    // generic one where its type arguments are known (a creation) shows them
    // put in: `LogLine[int] { value: int, … }`, defaults as written.
    if (symbol.Kind == SymbolKind.Struct
        && program.Structs.FirstOrDefault(s => s.NameSpan == symbol.Definition) is { } declaration)
    {
      if (symbol.Type is StructTypeSymbol { TypeArguments.Count: > 0 } instance
          && instance.TypeArguments.Any(a => a is not TypeParameterSymbol && a != TypeSymbol.Unknown))
      {
        var fields = declaration.Fields.Select(f =>
        {
          var type = instance.Field(f.Name)?.Type.ToString() ?? "unknown";
          // a field copied in from another file has its default written there
          var fallback = f.Default is { } value && Inside(value.Span, declaration.Span)
            ? $" = {source[value.Span.Start.Index..value.Span.End.Index]}"
            : "";
          return $"  {f.Name}: {type}{fallback}";
        });
        return $"{instance} {{\n{string.Join("\n", fields)}\n}}";
      }

      return source[declaration.Span.Start.Index..declaration.Span.End.Index];
    }

    if (symbol.Kind == SymbolKind.Enum
        && program.Enums.FirstOrDefault(e => e.NameSpan == symbol.Definition) is { } enumDeclaration)
    {
      return EnumText(enumDeclaration, source);
    }

    // A type alias shows its declaration: `type Grid = [Pos: string]`.
    if (symbol.Kind == SymbolKind.TypeAlias
        && program.TypeAliases.FirstOrDefault(a => a.NameSpan == symbol.Definition) is { } alias)
    {
      return source[alias.Span.Start.Index..alias.Span.End.Index];
    }

    // A trait shows its declaration, a trait's function its signature there.
    if (symbol.Kind == SymbolKind.Trait
        && program.Traits.FirstOrDefault(t => t.NameSpan == symbol.Definition) is { } trait)
    {
      return source[trait.Span.Start.Index..trait.Span.End.Index];
    }

    if (symbol.Function is null
        && program.Traits.SelectMany(t => t.Functions).FirstOrDefault(f => f.NameSpan == symbol.Definition) is
          { } traitFunction)
    {
      return source[traitFunction.Span.Start.Index..traitFunction.Span.End.Index];
    }

    // A case used as a value is a function that makes one: described the same.
    if (symbol.Kind == SymbolKind.Case
        && (symbol.Type as EnumTypeSymbol ?? (symbol.Type as FunctionTypeSymbol)?.ReturnType as EnumTypeSymbol) is
          { } caseType
        && caseType.Definition.Cases.FirstOrDefault(c => c.Name == symbol.Name) is { } caseInfo)
    {
      return CaseDetail(caseInfo, caseType);
    }

    if (symbol.Function is { } function)
    {
      var start = function.Span.Start.Index;
      var end = function.Body.Span.Start.Index;
      return end > start ? source[start..end].TrimEnd() : $"fn {symbol.Name}: {symbol.Type}";
    }

    return $"{(symbol.Mutable ? "mut " : "")}{symbol.Name}: {symbol.Type}";
  }

  // Gives the errors: the compile errors, or the runtime error. Warnings go
  // to `warnings`, before the program runs, so they can be shown first.
  // path is the source's file, where its own modules are found from. With
  // trace, every pipe stage writes its value to debug as it runs.
  // exited gets the code when the program stops with `exit`. input is what
  // the program reads with std.io's read_line (nothing when null), arguments
  // what it gets as its command-line arguments.
  // Called with every program Run runs that a lone file would run the same
  // way (no path, input or arguments): the tests set it to collect a corpus
  // that checks the native backend against the VM (bench/native_check.py).
  internal static Action<string>? ProgramRun;

  public static IReadOnlyList<Diagnostic> Run(string source, TextWriter output, TextWriter? debug = null,
    Action<IReadOnlyList<Diagnostic>>? warnings = null, string? path = null, bool trace = false,
    Action<int>? exited = null, TextReader? input = null, IReadOnlyList<string>? arguments = null,
    IReadOnlyDictionary<string, string>? environment = null)
  {
    if (path is null && input is null && arguments is null && environment is null && !trace)
    {
      ProgramRun?.Invoke(source);
    }

    var compiled = TryCompile(source, SourceKind.Program, path, null, out var chunk, out var diagnostics,
      out var found, trace);
    if (found.Count > 0)
    {
      warnings?.Invoke(found);
    }

    return compiled ? RunChunk(chunk!, output, debug, exited, input, arguments, environment) : diagnostics!;
  }

  // readFile may give a module's text instead of the disk's (an editor's
  // unsaved file), or null to read the disk.
  // With `comptime` false, comptime expressions aren't worked out (an
  // editor compiling on every change), only checked.
  public static CompileResult Compile(string source, SourceKind kind = SourceKind.Program, string? path = null,
    Func<string, string?>? readFile = null, bool trace = false, bool comptime = true)
  {
    var outer = SkipComptime;
    SkipComptime = !comptime;
    try
    {
      return TryCompile(source, kind, path, readFile, out var chunk, out var diagnostics, out var warnings, trace)
        ? new CompileResult(chunk, warnings)
        : new CompileResult(diagnostics, warnings);
    }
    finally
    {
      SkipComptime = outer;
    }
  }

  [ThreadStatic] private static bool SkipComptime;

  // For the editor, which wants both: the file compiled for its errors and
  // warnings, and described as Analyze describes it, from the same check
  // rather than a second one. A file that doesn't get as far as the checker
  // (a parse error, a module that can't be loaded) is analysed on its own,
  // as Analyze does with broken code.
  // With a cache, the modules it holds are used again where they can be
  // (see ModuleCache), and those checked afresh are kept in it.
  public static (CompileResult Compiled, AnalysisResult Analysis) CompileAndAnalyze(string source,
    SourceKind kind = SourceKind.Program, string? path = null, Func<string, string?>? readFile = null,
    ModuleCache? cache = null)
  {
    AnalysisResult? analysis = null;
    DescribeInto = described => analysis = described;
    ReuseFrom = cache;
    try
    {
      var compiled = Compile(source, kind, path, readFile, comptime: false);
      return (compiled, analysis ?? Analyze(source, path, readFile));
    }
    finally
    {
      DescribeInto = null;
      ReuseFrom = null;
    }
  }

  // Set by CompileAndAnalyze for the compile it starts, as DescribeInto is.
  [ThreadStatic] private static ModuleCache? ReuseFrom;

  // Set by a native build with a cache for the compile it starts, as
  // ReuseFrom is: the impls the program registered on its modules' traits
  // are left on when it compiles, since the backend compiles it after,
  // which then takes them off (see TypeChecker.UndoTraitWrites).
  [ThreadStatic] private static bool KeepTraitWrites;

  // Set by CompileAndAnalyze for the compile it starts (and taken by it, so
  // a compile started inside it describes nothing).
  [ThreadStatic] private static Action<AnalysisResult>? DescribeInto;

  // Warnings come from the type checker, so a file that doesn't parse has
  // none yet.
  //
  // The program's own modules are checked and compiled first, each before
  // the files that use it, into the same chunk.
  // onChecked, when given, gets the program as the checker checked it (its
  // namespaces' uses expanded) and the checker, for the native backend.
  private static bool TryCompile(string source, SourceKind kind, string? path, Func<string, string?>? readFile,
    [NotNullWhen(true)] out Chunk? chunk, [NotNullWhen(false)] out IReadOnlyList<Diagnostic>? diagnostics,
    out IReadOnlyList<Diagnostic> warnings, bool trace = false, Action<ProgramNode, TypeChecker>? onChecked = null,
    Action<TypeChecker>? onModuleChecked = null, Action<TypeChecker, Compiler>? onCompiled = null,
    Action<IReadOnlyList<LoadedModule>, ProgramNode>? onLoaded = null)
  {
    try
    {
      return TryCompileInner(source, kind, path, readFile, out chunk, out diagnostics, out warnings, trace,
        onChecked, onModuleChecked, onCompiled, onLoaded);
    }
    catch (InsufficientExecutionStackException)
    {
      chunk = null;
      warnings = [];
      diagnostics = [TooDeep()];
      return false;
    }
  }

  // A program compiled for hot reload: the files it was made of come to
  // `loaded`, so what changed can be told.
  internal static bool TryCompileForHotReload(string source, string path,
    [NotNullWhen(true)] out Chunk? chunk, [NotNullWhen(false)] out IReadOnlyList<Diagnostic>? diagnostics,
    out IReadOnlyList<Diagnostic> warnings, Action<IReadOnlyList<LoadedModule>, ProgramNode> loaded) =>
    TryCompile(source, SourceKind.Program, path, null, out chunk, out diagnostics, out warnings, onLoaded: loaded);

  // A program compiled for the debugger: with a Statement instruction at
  // each statement's start and what the debugger needs to know of its
  // chunks (see Chunk.Debug).
  // The checker and the compiler come back too, so expressions typed while
  // the program is paused can be checked and compiled where it is.
  internal static bool TryCompileForDebugger(string source, string path, Func<string, string?>? readFile,
    [NotNullWhen(true)] out Chunk? chunk, [NotNullWhen(false)] out IReadOnlyList<Diagnostic>? diagnostics,
    out IReadOnlyList<Diagnostic> warnings, out TypeChecker? checker, out Compiler? compiler)
  {
    Chunk.CompilingForDebugger = true;
    TypeChecker? programChecker = null;
    Compiler? programCompiler = null;
    try
    {
      var compiled = TryCompile(source, SourceKind.Program, path, readFile, out chunk, out diagnostics, out warnings,
        onCompiled: (c, p) => (programChecker, programCompiler) = (c, p));
      checker = programChecker;
      compiler = programCompiler;
      return compiled;
    }
    finally
    {
      Chunk.CompilingForDebugger = false;
    }
  }

  // The parser keeps a tree within Parser.MaxDepth, which the CLI's and the
  // server's stacks hold; a host running the pipeline on a smaller stack
  // (1 MB is usual) may run short before that, and gets this instead of a
  // .NET stack overflow, which ends the process.
  internal static Diagnostic TooDeep()
  {
    var start = new Position(0, 1, 1);
    return new Diagnostic("this program is nested too deeply to compile on this thread's stack",
      new Span(start, start));
  }

  private static bool TryCompileInner(string source, SourceKind kind, string? path, Func<string, string?>? readFile,
    [NotNullWhen(true)] out Chunk? chunk, [NotNullWhen(false)] out IReadOnlyList<Diagnostic>? diagnostics,
    out IReadOnlyList<Diagnostic> warnings, bool trace, Action<ProgramNode, TypeChecker>? onChecked,
    Action<TypeChecker>? onModuleChecked, Action<TypeChecker, Compiler>? onCompiled,
    Action<IReadOnlyList<LoadedModule>, ProgramNode>? onLoaded = null)
  {
    var describe = DescribeInto;
    DescribeInto = null;
    var cache = ReuseFrom;
    ReuseFrom = null;
    var keepTraitWrites = KeepTraitWrites;
    KeepTraitWrites = false;
    var excluded = new HashSet<string>();
    while (true)
    {
      try
      {
        return TryCompileAttempt(source, kind, path, readFile, out chunk, out diagnostics, out warnings, trace,
          onChecked, onModuleChecked, onCompiled, onLoaded, describe, cache, excluded, keepTraitWrites);
      }
      catch (ModuleReuseConflict conflict) when (excluded.Add(conflict.Module))
      {
        // checked afresh this time
      }
    }
  }

  // The file's modules loaded, and which of them the cache holds checked
  // as they are now, to use again.
  private static (LoadResult Loaded, HashSet<string> Reusable) LoadReusing(ParseResult parsed, string? ownPath,
    Func<string, string?>? readFile, ModuleCache? cache, IReadOnlySet<string> excluded)
  {
    LoadResult loaded;
    HashSet<string> reusable;
    if (cache is null)
    {
      loaded = LoadModules(parsed, ownPath, readFile);
      reusable = [];
    }
    else
    {
      // The trees of texts seen before, which are only right for modules
      // used again as they were checked: one checked afresh gets a tree of
      // its own (what a check keeps by tree, such as a function's body
      // worked out while compiling, would otherwise be another check's).
      cache.Hits.Clear();
      loaded = LoadModules(parsed, ownPath, readFile, cache.ParseOf);
      reusable = cache.Reusable(loaded.Modules, excluded);
      if (loaded.Modules.Any(m => !reusable.Contains(m.Path) && cache.Hits.Contains(m.File)))
      {
        loaded = LoadModules(parsed, ownPath, readFile, cache.FreshParse);
        reusable = cache.Reusable(loaded.Modules, excluded);
      }
    }

    return (loaded, reusable);
  }

  // Each module checked, or taken from the cache as it was checked, its
  // exports into types in load order, as the modules after it import them.
  private static LoadResult CheckModules(Dictionary<string, ModuleTypes> types, LoadResult loaded,
    HashSet<string> reusable, ModuleCache? cache, DiagnosticBag bag, Dictionary<string, TypeChecker> checkedPrograms,
    bool recordTypes, out List<(LoadedModule Module, TypeChecker Checker, IReadOnlyList<Diagnostic> Warnings)> checkedModules)
  {
    checkedModules = [];
    // the modules as they were loaded, or as they were checked before
    loaded = loaded with
    {
      Modules = [.. loaded.Modules.Select(m => reusable.Contains(m.Path) ? cache!.Entries[m.Path].Module : m)],
    };
    foreach (var module in loaded.Modules)
    {
      var standard = IsStandardLibraryFile(module.File);
      TypeChecker moduleChecker;
      IReadOnlyList<Diagnostic> moduleWarnings;
      if (reusable.Contains(module.Path))
      {
        var entry = cache!.Entries[module.Path];
        moduleChecker = entry.Checker;
        moduleChecker.Frozen = true;
        foreach (var reported in entry.Diagnostics)
        {
          bag.Add(reported);
        }

        types[module.Path] = entry.Exports;
        moduleWarnings = entry.Warnings;
      }
      else
      {
        var reportedBefore = bag.Count;
        moduleChecker = new TypeChecker(module.Parsed.Program, NativeDeclarations, bag, library: standard,
          imports: types, preludeEnums: PreludeEnums, prelude: PreludeProgram)
        {
          RecordTypes = recordTypes,
          IsModuleFile = true,
          ModulePath = module.Path,
        };
        moduleChecker.Check();
        types[module.Path] = moduleChecker.Exports();
        moduleWarnings = moduleChecker.Warnings;
        if (cache is not null)
        {
          cache.Entries[module.Path] = new ModuleCache.Entry(module, moduleChecker, types[module.Path],
            [.. bag.Skip(reportedBefore)], moduleWarnings,
            module.Uses.Where(checkedPrograms.ContainsKey).ToDictionary(u => u, u => checkedPrograms[u]));
        }
      }

      checkedPrograms[module.Path] = moduleChecker;
      checkedModules.Add((module, moduleChecker, moduleWarnings));
    }

    return loaded;
  }

  private static bool TryCompileAttempt(string source, SourceKind kind, string? path, Func<string, string?>? readFile,
    [NotNullWhen(true)] out Chunk? chunk, [NotNullWhen(false)] out IReadOnlyList<Diagnostic>? diagnostics,
    out IReadOnlyList<Diagnostic> warnings, bool trace, Action<ProgramNode, TypeChecker>? onChecked,
    Action<TypeChecker>? onModuleChecked, Action<TypeChecker, Compiler>? onCompiled,
    Action<IReadOnlyList<LoadedModule>, ProgramNode>? onLoaded, Action<AnalysisResult>? describe,
    ModuleCache? cache, IReadOnlySet<string> excluded, bool keepTraitWrites = false)
  {
    // A standard library file may use other standard modules
    // (std.time.date_times uses std.time.dates), never a file of its own.
    var ownPath = kind == SourceKind.StandardLibrary ? null : path;
    var parsed = ExpandNamespaceUses(Parse(source), RootOf(ownPath));
    warnings = [];
    var (loaded, reusable) = LoadReusing(parsed, ownPath, readFile, cache, excluded);
    parsed = ExpandEmbeds(loaded.Main ?? parsed, loaded.Modules);
    if (parsed.Diagnostics.Any() || loaded.Diagnostics.Any())
    {
      chunk = null;
      diagnostics = Sorted([.. parsed.Diagnostics, .. loaded.Diagnostics]);
      return false;
    }

    var bag = new DiagnosticBag();
    var found = new List<Diagnostic>();
    var types = new Dictionary<string, ModuleTypes>();
    var resultOperators = new Dictionary<string, IReadOnlyDictionary<Expression, bool>>();
    var traitTargets = new Dictionary<string, IReadOnlyDictionary<Expression, TraitTarget>>();
    var traitDictionaries = new Dictionary<string, IReadOnlyDictionary<CallExpression, IReadOnlyList<DictionarySource>>>();
    var defaultImplFunctions = new Dictionary<string, IReadOnlyList<FunctionDeclaration>>();
    var seqLoops = new Dictionary<string, IReadOnlySet<ForExpression>>();
    var openRanges = new Dictionary<string, IReadOnlySet<EndlessRangeExpression>>();
    var rangeLists = new Dictionary<string, IReadOnlySet<Expression>>();
    // read once the program is checked too: it may ask a module for copies
    var checkedPrograms = new Dictionary<string, TypeChecker>();
    if (cache is not null)
    {
      cache.LastReused = reusable.Count;
      cache.LastChecked = loaded.Modules.Count - reusable.Count;
    }

    loaded = CheckModules(types, loaded, reusable, cache, bag, checkedPrograms, onModuleChecked is not null,
      out var checkedModules);
    foreach (var (module, moduleChecker, moduleWarnings) in checkedModules)
    {
      var standard = IsStandardLibraryFile(module.File);
      onModuleChecked?.Invoke(moduleChecker);
      resultOperators[module.Path] = moduleChecker.ResultOperators;
      traitTargets[module.Path] = moduleChecker.TraitTargets;
      traitDictionaries[module.Path] = moduleChecker.TraitDictionaries;
      defaultImplFunctions[module.Path] = moduleChecker.DefaultImplFunctions;
      seqLoops[module.Path] = moduleChecker.SeqLoops;
      openRanges[module.Path] = moduleChecker.OpenRanges;
      rangeLists[module.Path] = moduleChecker.RangeLists;
      // a package's warnings are its authors', as std's are
      if (!standard && !IsPackageModule(module.Path))
      {
        found.AddRange(moduleWarnings);
      }
    }

    // whether it got as far as a chunk, its impls on modules' traits then
    // kept for the caller to take off when keepTraitWrites asks it to
    var compiledFully = false;
    var checker = new TypeChecker(parsed.Program, NativeDeclarations, bag, library: kind == SourceKind.StandardLibrary,
      imports: types, preludeEnums: PreludeEnums, prelude: PreludeProgram)
    {
      RecordTypes = onChecked is not null,
      ForkWrites = cache is not null,
    };
    try
    {
      checker.Check();
      // what the program asked the modules for went into forks of them,
      // which are what gets compiled (see TypeChecker.ForkWrites)
      foreach (var (original, fork) in checker.Forks)
      {
        var at = original.ModulePath!;
        checkedPrograms[at] = fork;
        resultOperators[at] = fork.ResultOperators;
        traitTargets[at] = fork.TraitTargets;
        traitDictionaries[at] = fork.TraitDictionaries;
        defaultImplFunctions[at] = fork.DefaultImplFunctions;
        seqLoops[at] = fork.SeqLoops;
        openRanges[at] = fork.OpenRanges;
        rangeLists[at] = fork.RangeLists;
      }

      describe?.Invoke(Describe(source, parsed, checker, loaded.Modules, loaded.Modules, types));
      var program = checker.Program;
      onChecked?.Invoke(program, checker);
      found.AddRange(checker.Warnings);
      warnings = Sorted(found);

      // the modules and the program, into one chunk: once for the comptime
      // expressions (see Pipeline.Comptime), once for the program
      (Chunk Chunk, Compiler Compiler) CompileAll(Func<string, ProgramNode> moduleProgram, ProgramNode mainProgram)
      {
        var shared = new Chunk();
        var modules = new Dictionary<string, Compiler.CompiledModule>();
        var slot = 0;
        foreach (var module in loaded.Modules)
        {
          var moduleKind = IsStandardLibraryFile(module.File) ? SourceKind.StandardLibrary : SourceKind.Program;
          var moduleCompiler = new Compiler(moduleProgram(module.Path), bag, moduleKind,
            StandardFunctionsFor(module.Parsed), modules, shared, slot, loaded.Root)
          {
            TraceSource = trace && moduleKind != SourceKind.StandardLibrary ? module.Source : null,
            HideSpans = moduleKind == SourceKind.StandardLibrary,
            HotKeyPrefix = module.Path + ".",
            PreludeEnums = PreludeEnums,
            PreludeTraitFunctions = PreludeTraitFunctions,
            StandardModules = StandardModulePaths,
            StandardModuleNames = StandardLibrary.ModuleNames,
            ResultOperators = resultOperators[module.Path],
            StandardResolutions = LazyStandardResolutions,
            TraitTargets = traitTargets[module.Path],
            TraitDictionaries = traitDictionaries[module.Path],
            DefaultImplFunctions = defaultImplFunctions[module.Path],
            SeqLoops = seqLoops[module.Path],
            OpenRanges = openRanges[module.Path],
            RangeLists = rangeLists[module.Path],
          };
          moduleCompiler.Compile();
          modules[module.Path] = moduleCompiler.Exports();
          slot = moduleCompiler.GlobalCount;
        }

        var compiler = new Compiler(mainProgram, bag, kind, StandardFunctionsFor(parsed), modules, shared, slot,
          loaded.Root ?? (path is null ? null : ModuleRoot(path)))
        {
          TraceSource = trace ? source : null,
          PreludeEnums = PreludeEnums,
            PreludeTraitFunctions = PreludeTraitFunctions,
          StandardModules = StandardModulePaths,
          StandardModuleNames = StandardLibrary.ModuleNames,
          ResultOperators = checker.ResultOperators,
          StandardResolutions = LazyStandardResolutions,
          TraitTargets = checker.TraitTargets,
          TraitDictionaries = checker.TraitDictionaries,
          DefaultImplFunctions = checker.DefaultImplFunctions,
          SeqLoops = checker.SeqLoops,
          OpenRanges = checker.OpenRanges,
          RangeLists = checker.RangeLists,
        };
        return (compiler.Compile(), compiler);
      }

      var comptime = loaded.Modules.SelectMany(m => checkedPrograms[m.Path].ComptimeExpressions)
        .Concat(checker.ComptimeExpressions).ToList();
      if (comptime.Count > 0 && !bag.Any() && !SkipComptime)
      {
        var ids = comptime.Select((expression, index) => (expression, index))
          .ToDictionary(c => c.expression, c => c.index);
        RunComptime(comptime, bag, found, ComptimeCacheFile(source, path, loaded.Modules),
          () =>
          {
            var run = CompileAll(modulePath => ComptimeProgram(checkedPrograms[modulePath], ids, module: true),
              ComptimeProgram(checker, ids, module: false)).Chunk;
            run.ProjectFolder = path is null ? null : Path.GetFullPath(ModuleRoot(path));
            run.SourcePath = path;
            run.Configuration = BuildConfiguration;
            return run;
          });
        warnings = Sorted(found);
      }

      // compiled even with errors, since the compiler finds some of its own
      var (compiled, compiler) = CompileAll(modulePath => checkedPrograms[modulePath].Program, program);
      if (comptime.Count > 0 && !bag.Any() && !SkipComptime)
      {
        RelinkComptimeFunctions(compiled, bag, comptime[0].Span);
      }

      if (bag.Any())
      {
        chunk = null;
        diagnostics = Sorted(bag);
        return false;
      }

      diagnostics = null;
      compiled.ProjectFolder = path is null ? null : Path.GetFullPath(ModuleRoot(path));
      compiled.SourcePath = path;
      compiled.Configuration = BuildConfiguration;
      chunk = compiled;
      onCompiled?.Invoke(checker, compiler);
      onLoaded?.Invoke(loaded.Modules, parsed.Program);
      compiledFully = true;
      return true;
    }
    finally
    {
      // the modules' traits as they were checked, for the next check
      if (!(compiledFully && keepTraitWrites))
      {
        checker.UndoTraitWrites();
      }
    }
  }

  // The standard library's functions with bodies that a program may use,
  // compiled into it: those whose name appears in it, and the ones their
  // bodies name in turn, in the order the files declare them. A program
  // that names none compiles as if they didn't exist. A standard library
  // file gets them the same way, its own included: its own declarations are
  // ordinary functions of the file, while these are reached by full path.
  private static IReadOnlyList<StandardFunction> StandardFunctionsFor(ParseResult parsed)
  {
    var functions = StandardLibrary.Functions;
    var named = parsed.Tokens.Where(t => t.Kind == TokenKind.Identifier).Select(t => t.Text).ToHashSet();
    var included = new HashSet<StandardFunction>(ReferenceEqualityComparer.Instance);
    var added = true;
    while (added)
    {
      added = false;
      foreach (var function in functions)
      {
        if (named.Contains(function.Declaration.Name) && included.Add(function))
        {
          named.UnionWith(function.Names);
          added = true;
        }
      }
    }

    return [.. functions.Where(included.Contains)];
  }

  private static IReadOnlyList<Diagnostic> RunChunk(Chunk chunk, TextWriter output, TextWriter? debug,
    Action<int>? exited, TextReader? input = null, IReadOnlyList<string>? arguments = null,
    IReadOnlyDictionary<string, string>? environment = null)
  {
    var vm = new VirtualMachine(chunk, output, debug, input, arguments, environment);
    var diagnostic = vm.Run();
    if (vm.ExitCode is { } code)
    {
      exited?.Invoke(code);
    }

    return diagnostic is not null ? [diagnostic] : [];
  }

  // The module a file of the standard library is, from its place under the
  // Std folder (a folder is a namespace): std.time.dates, or null for the
  // prelude.
  internal static string? StandardModuleOf(string path)
  {
    var relative = Path.ChangeExtension(Path.GetRelativePath(StandardLibraryFolder, path), null)
      .Replace(Path.DirectorySeparatorChar, '.').Replace('/', '.');
    return relative == "prelude" ? null : $"{Runtime.Modules.Root}.{relative}";
  }

  private static StandardLibrary LoadStandardLibrary()
  {
    var moduleHeaders = new Dictionary<string, (string Documentation, string File)>();
    var declarations = new Dictionary<(string? Module, string Name), List<BuiltinDeclaration>>();
    var nativeDeclarations = new Dictionary<(string? Module, string Name), List<NativeFunctionDeclaration>>();
    // By reference: two shapes can be equal records in different files.
    var nativeDocumentation = new Dictionary<NativeFunctionDeclaration, string>(ReferenceEqualityComparer.Instance);
    var functions = new List<StandardFunction>();
    var functionFiles = new List<ParseResult>();
    var structs = new Dictionary<string, StructDeclaration>();
    var enums = new List<EnumDeclaration>();
    LoadedModule? prelude = null;
    var moduleFiles = new Dictionary<string, string>();
    var moduleNames = new Dictionary<string, IReadOnlyList<string>>();
    var folder = StandardLibraryFolder;

    if (Directory.Exists(folder))
    {
      // A folder is a namespace and a file a module: Std/time/dates.fors is
      // std.time.dates. Only the top folder's prelude.fors is the prelude.
      foreach (var path in Directory.EnumerateFiles(folder, "*.fors", SearchOption.AllDirectories)
                 .Order(StringComparer.Ordinal))
      {
        var module = StandardModuleOf(path);

        string source;
        try
        {
          source = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
          // skip file if reading fails
          continue;
        }

        // With its path, so a declaration's spans say which file they are
        // in (the editor describes Project from project.fors).
        var result = Parse(source, path);
        if (module is not null)
        {
          moduleHeaders[module] = (DocumentationComments.Header(result.Comments, result.Tokens), path);
        }

        foreach (var native in result.Program.NativeFunctions)
        {
          var signature = source[(native.Span.Start.Index + "native".Length)..native.Span.End.Index].TrimStart();
          var documentation = DocumentationComments.Above(result.Comments, native.Span.Start.Line);
          var key = (module, native.Name);
          ref var inner = ref CollectionsMarshal.GetValueRefOrAddDefault(declarations, key, out _);
          inner ??= [];
          inner.Add(new BuiltinDeclaration(signature, documentation, path, native.Span));

          ref var shapes = ref CollectionsMarshal.GetValueRefOrAddDefault(nativeDeclarations, key, out _);
          shapes ??= [];
          shapes.Add(native);
          nativeDocumentation[native] = documentation;
        }

        // A file that marks what it gives with `pub` is a module, loaded,
        // checked and compiled as the program's own modules are (so it may
        // declare types); its functions aren't standard functions.
        if (module is not null && IsModuleFile(result.Program))
        {
          moduleFiles[module] = path;
          var program = result.Program;
          moduleNames[module] =
          [
            .. program.Functions.Where(f => f.IsPublic).Select(f => f.Name),
            .. program.Structs.Where(d => d.IsPublic).Select(d => d.Name),
            .. program.Enums.Where(d => d.IsPublic).SelectMany(d => d.Cases.Select(c => c.Name).Prepend(d.Name)),
            .. program.Traits.Where(d => d.IsPublic).Select(d => d.Name),
            .. program.TypeAliases.Where(d => d.IsPublic).Select(d => d.Name),
            .. program.Statements.OfType<BindStatement>().Where(b => b.IsPublic).Select(b => b.Name),
          ];
          continue;
        }

        foreach (var declaration in result.Program.Structs)
        {
          structs.TryAdd(declaration.Name, declaration);
        }

        if (module is null)
        {
          prelude = new LoadedModule("", path, source, Parse(source, path));
          enums.AddRange(prelude.Parsed.Program.Enums);
        }

        // A function with a body is described like a native with one shape:
        // its declaration up to the body.
        foreach (var function in result.Program.Functions)
        {
          var end = Math.Max(function.Span.Start.Index, function.Body.Span.Start.Index);
          var signature = source[function.Span.Start.Index..end].TrimEnd();
          var span = new Span(function.Span.Start, PositionAt(source, function.Span.Start.Index + signature.Length));
          var view = new NativeFunctionDeclaration(function.Name, function.TypeParameters, function.Parameters,
            function.ReturnType, span);
          var documentation = DocumentationComments.Above(result.Comments, function.Span.Start.Line);
          var key = (module, function.Name);
          ref var inner = ref CollectionsMarshal.GetValueRefOrAddDefault(declarations, key, out _);
          inner ??= [];
          inner.Add(new BuiltinDeclaration(signature, documentation, path, span));

          ref var shapes = ref CollectionsMarshal.GetValueRefOrAddDefault(nativeDeclarations, key, out _);
          shapes ??= [];
          shapes.Add(view);
          nativeDocumentation[view] = documentation;
          var names = result.Tokens
            .Where(t => t.Kind == TokenKind.Identifier
                        && t.Span.Start.Index >= function.Body.Span.Start.Index
                        && t.Span.End.Index <= function.Body.Span.End.Index)
            .Select(t => t.Text)
            .ToHashSet();
          functions.Add(new StandardFunction(module, function, view, names));
          if (!functionFiles.Contains(result))
          {
            functionFiles.Add(result);
          }
        }
      }
    }

    var modulePaths = Runtime.Builtins.Functions
      .Select(f => f.Module)
      .Concat(functions.Select(f => f.Module))
      .Concat(moduleFiles.Keys)
      .OfType<string>()
      .Distinct()
      .ToList();

    var moduleInfos = modulePaths
      .Select(p => moduleHeaders.TryGetValue(p, out var header)
        ? new ModuleInfo(p, IsNamespace: false, header.Documentation, header.File)
        : new ModuleInfo(p, IsNamespace: false, "", null));

    var namespacePaths = new HashSet<string>();
    foreach (var path in modulePaths)
    {
      for (var dot = path.IndexOf('.'); dot >= 0; dot = path.IndexOf('.', dot + 1))
      {
        var prefix = path[..dot];
        if (!modulePaths.Contains(prefix))
        {
          namespacePaths.Add(prefix);
        }
      }
    }

    var namespaces = namespacePaths.Select(n => moduleHeaders.TryGetValue(n, out var header)
      ? new ModuleInfo(n, IsNamespace: true, header.Documentation, header.File)
      : new ModuleInfo(n, IsNamespace: true, "", null));

    IReadOnlyList<ModuleInfo> modules =
    [
      .. namespaces.Concat(moduleInfos).OrderBy(m => m.Path, StringComparer.Ordinal)
    ];

    IReadOnlyList<BuiltinInfo> builtins =
    [
      .. Runtime.Builtins.Functions.Select(f => new BuiltinInfo(
        f.Name, f.Module, f.Arity,
        declarations.TryGetValue((f.Module, f.Name), out var found) ? found : [])),
      .. functions.Select(f => new BuiltinInfo(
        f.Declaration.Name, f.Module, f.Declaration.Parameters.Count, declarations[(f.Module, f.Declaration.Name)]))
    ];

    return new StandardLibrary(builtins, modules,
      nativeDeclarations.ToDictionary(e => e.Key, IReadOnlyList<NativeFunctionDeclaration> (e) => e.Value),
      nativeDocumentation, functions)
    {
      Structs = structs, Enums = enums, Prelude = prelude, ModuleFiles = moduleFiles, ModuleNames = moduleNames,
      FunctionFiles = functionFiles,
    };
  }

  // A standard library file written as a module: one that marks something
  // `pub`, and declares no natives.
  private static bool IsModuleFile(ProgramNode program) =>
    program.NativeFunctions.Count == 0
    && (program.Functions.Any(f => f.IsPublic) || program.Structs.Any(s => s.IsPublic)
        || program.Enums.Any(e => e.IsPublic) || program.Statements.OfType<BindStatement>().Any(b => b.IsPublic));

  // The position of a character index, counting lines and UTF-16 columns
  // from 1 as the lexer does.
  private static Position PositionAt(string source, int index)
  {
    var line = 1;
    var lineStart = 0;
    for (var i = 0; i < index; i++)
    {
      if (source[i] == '\n')
      {
        line++;
        lineStart = i + 1;
      }
    }

    return new Position(index, line, index - lineStart + 1);
  }
}
