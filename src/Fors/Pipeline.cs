using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Fors.Bytecode;
using Fors.Compiling;
using Fors.Lexing;
using Fors.Parsing;
using Fors.Runtime;

namespace Fors;

public static class Pipeline
{
  private static readonly Lazy<IReadOnlyList<BuiltinInfo>> LazyBuiltins = new(LoadBuiltins);

  public static IReadOnlyList<BuiltinInfo> Builtins => LazyBuiltins.Value;

  public static readonly IReadOnlyList<string> Keywords = [.. Lexer.Keywords.Keys];

  public static ParseResult Parse(string source)
  {
    var diagnostics = new DiagnosticBag();
    var lexer = new Lexer(source, diagnostics);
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

  public static IReadOnlyList<Diagnostic> Run(string source, TextWriter output, TextWriter? debug = null)
  {
    return TryCompile(source, out var chunk, out var diagnostics)
      ? RunChunk(chunk, output, debug)
      : diagnostics;
  }

  public static BytecodeRunResult RunBytecode(byte[] bytecode, TextWriter output, TextWriter? debug = null)
  {
    if (!ChunkReader.TryRead(bytecode, out var chunk, out var sourceName, out var error))
    {
      return new BytecodeRunResult(error, sourceName, []);
    }

    var diagnostics = RunChunk(chunk, output, debug);
    return new BytecodeRunResult(null, sourceName, diagnostics);
  }

  public static CompileResult Compile(string source)
  {
    return TryCompile(source, out var chunk, out var diagnostics)
      ? new CompileResult(Disassembler.Disassemble(chunk), [])
      : new CompileResult("", diagnostics);
  }

  public static BuildResult Build(string source, string sourceName)
  {
    if (!TryCompile(source, out var chunk, out var diagnostics))
    {
      return new BuildResult([], diagnostics);
    }

    var bytes = ChunkWriter.Write(chunk, sourceName);
    return new BuildResult(bytes, []);
  }

  private static bool TryCompile(string source, [NotNullWhen(true)] out Chunk? chunk,
    [NotNullWhen(false)] out IReadOnlyList<Diagnostic>? diagnostics)
  {
    var parsed = Parse(source);
    if (parsed.Diagnostics.Any())
    {
      chunk = null;
      diagnostics = parsed.Diagnostics;
      return false;
    }

    var bag = new DiagnosticBag();
    var compiler = new Compiler(parsed.Program, bag);
    var compiled = compiler.Compile();
    if (bag.Any())
    {
      chunk = null;
      diagnostics = [.. bag.OrderBy(d => d.Span.Start.Index)];
      return false;
    }

    diagnostics = null;
    chunk = compiled;
    return true;
  }

  private static IReadOnlyList<Diagnostic> RunChunk(Chunk chunk, TextWriter output, TextWriter? debug)
  {
    var vm = new VirtualMachine(chunk, output, debug);
    var diagnostic = vm.Run();
    return diagnostic is not null ? [diagnostic] : [];
  }

  private static IReadOnlyList<BuiltinInfo> LoadBuiltins()
  {
    var declarations = new Dictionary<(string? Module, string Name), List<BuiltinDeclaration>>();
    var folder = Path.Combine(AppContext.BaseDirectory, "Std");

    if (Directory.Exists(folder))
    {
      foreach (var path in Directory.EnumerateFiles(folder, "*.fors"))
      {
        var filename = Path.GetFileNameWithoutExtension(path);
        var module = filename == "prelude" ? null : $"{Modules.Root}.{filename}";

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

        var result = Parse(source);
        foreach (var native in result.Program.NativeFunctions)
        {
          var signature = source[(native.Span.Start.Index + "native".Length)..native.Span.End.Index].TrimStart();
          var documentation = DocumentationComments.Above(result.Comments, native.Span.Start.Line);
          var key = (module, native.Name);
          ref var inner = ref CollectionsMarshal.GetValueRefOrAddDefault(declarations, key, out _);
          inner ??= [];
          inner.Add(new BuiltinDeclaration(signature, documentation, path, native.Span));
        }
      }
    }

    return
    [
      .. Runtime.Builtins.Functions.Select(f => new BuiltinInfo(
        f.Name, f.Module, f.Arity,
        declarations.TryGetValue((f.Module, f.Name), out var found) ? found : []))
    ];
  }
}
