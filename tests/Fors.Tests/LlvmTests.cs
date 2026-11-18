using System.Diagnostics;
using Fors.Cli;

namespace Fors.Tests;

// The LLVM experiment: `fors build --experimental-llvm` writes a program as LLVM IR and
// links it with the Rust runtime (runtime/). The IR is checked here as text;
// the programs are also built and run, and must print what the VM prints,
// when clang, cargo and the runtime's functions are all there (the tests
// return early otherwise).
public sealed class LlvmTests : IDisposable
{
  private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fors-llvm-{Guid.NewGuid():N}");

  public LlvmTests()
  {
    Directory.CreateDirectory(_folder);
  }

  public void Dispose()
  {
    Directory.Delete(_folder, recursive: true);
  }

  private static string Text(string source, Span span) => source[span.Start.Index..span.End.Index];

  // Writing the IR

  [Fact]
  public void AFunction_IsAnLlvmFunction()
  {
    var result = Pipeline.EmitLlvm("fn fib(n: int): int { if n < 2 { n } else { fib(n - 1) + fib(n - 2) } }\n"
                                   + "30 >> fib >> print", "fib.fors");

    Assert.Empty(result.Diagnostics);
    Assert.Contains("define internal i64 @fors.fib(i64 %p.n)", result.Text);
    Assert.Contains("define i32 @main()", result.Text);
    Assert.Contains("call void @fors_set_file(", result.Text);
    Assert.Contains("@llvm.ssub.with.overflow.i64", result.Text);
    Assert.Contains("call void @fors_print_int(", result.Text);
    Assert.Contains("c\"fib.fors\"", result.Text);
  }

  [Theory]
  [InlineData("(\"a\" < \"b\") >> print", "--experimental-llvm doesn't support this operator on text yet",
    "\"a\" < \"b\"")]
  [InlineData("\"{1.5}\" >> print", "--experimental-llvm doesn't support floats yet", "1.5")]
  [InlineData("[1: 2] -> m", "--experimental-llvm doesn't support maps yet", "[1: 2]")]
  [InlineData("[] -> xs\nxs >> print",
    "--experimental-llvm doesn't support a list whose items nothing tells the type of (write '-> xs: [int]') yet", "[]")]
  [InlineData("[1, 2] >> get(0) >> print",
    "--experimental-llvm doesn't support 'get' without '??' (it gives an optional) yet", "[1, 2] >> get(0)")]
  [InlineData("fn f(s: float): int { 1 }\n1 >> print",
    "--experimental-llvm doesn't support types other than int, bool, string, none and lists of them yet", "float")]
  [InlineData("struct P { x: int }\n1 >> print", "--experimental-llvm doesn't support structs yet", "struct P { x: int }")]
  [InlineData("fn id[T](x: T): T { x }\n1 >> print", "--experimental-llvm doesn't support generic functions yet", "id")]
  [InlineData("[1] >> for x { x } -> ys", "--experimental-llvm doesn't support a for whose list is used yet",
    "[1] >> for x { x }")]
  [InlineData("fn(x: int): int { x } -> f", "--experimental-llvm doesn't support lambdas yet", "fn(x: int): int { x }")]
  public void WhatIsntSupported_IsAnErrorWhereItIs(string source, string message, string covered)
  {
    var error = Pipeline.EmitLlvm(source, "x.fors").Diagnostics.First();

    Assert.Equal(message, error.Message);
    Assert.Equal(covered, Text(source, error.Span));
  }

  // Text

  private static string Ir(string source)
  {
    var result = Pipeline.EmitLlvm(source, "x.fors");
    Assert.Empty(result.Diagnostics);
    return result.Text;
  }

  [Fact]
  public void ALiteral_IsAConstantWithTheHeaderOfAnyText()
  {
    var ir = Ir("\"hello\" >> print\n\"hello\" >> print");

    Assert.Contains("@text.0 = private unnamed_addr constant { i64, i64, [5 x i8] } "
                    + "{ i64 -1, i64 5, [5 x i8] c\"hello\" }, align 8", ir);
    Assert.DoesNotContain("@text.1", ir);
    Assert.Contains("call void @fors_print_text(ptr @text.0)", ir);
  }

  [Fact]
  public void ALiteralsLength_CountsItsUtf8Bytes()
  {
    Assert.Contains("{ i64 -1, i64 7, [7 x i8] c\"\\C3\\A9 \\F0\\9F\\91\\8B\" }", Ir("\"é 👋\" >> print"));
    Assert.Contains("{ i64 -1, i64 3, [3 x i8] c\"a\\0Ab\" }", Ir("\"a\\nb\" >> print"));
    Assert.Contains("{ i64 -1, i64 0, [0 x i8] c\"\" }", Ir("\"\" >> print"));
  }

  [Fact]
  public void Joining_CallsTheRuntime()
  {
    Assert.Contains("call ptr @fors_text_concat(ptr @text.0, ptr @text.1)", Ir("\"a\" ++ \"b\" >> print"));
  }

  [Fact]
  public void Interpolation_JoinsEachPartAsText()
  {
    var ir = Ir("1 -> n\n\"n is {n}, {n > 0}\" >> print");

    Assert.Contains("call ptr @fors_text_from_int(i64", ir);
    Assert.Contains("call ptr @fors_text_from_bool(i1 zeroext", ir);
    Assert.Equal(3, ir.Split("call ptr @fors_text_concat(").Length - 1);
  }

  [Fact]
  public void StringOfAValue_CallsTheRuntime_AndOfTextIsTheTextItself()
  {
    Assert.Contains("call ptr @fors_text_from_int(i64 5)", Ir("5 >> string >> print"));
    Assert.Contains("call ptr @fors_text_from_bool(i1 zeroext true)", Ir("string(true) >> print"));
    Assert.DoesNotContain("@fors_text_from", Ir("\"a\" >> string >> print").Split("define i32 @main")[1]);
  }

  [Fact]
  public void EqualityAndLength_CallTheRuntime()
  {
    var ir = Ir("(\"a\" == \"b\") >> print\n(\"a\" != \"b\") >> print\n\"abc\" >> length >> print");

    Assert.Equal(2, ir.Split("call zeroext i1 @fors_text_equal(ptr @text.0, ptr @text.1)").Length - 1);
    Assert.Contains("call i64 @fors_text_length(ptr @text.2)", ir);
  }

  [Fact]
  public void TextInFunctionsAndVariables_IsAPointer()
  {
    var ir = Ir("fn shout(s: string): string { s ++ \"!\" }\n\"hi\" -> mut t\nt >> shout => t\nt >> print");

    Assert.Contains("define internal ptr @fors.shout(ptr %p.s)", ir);
    Assert.Contains("@g.t.", ir);
    Assert.Contains("internal global ptr null", ir);
  }

  [Fact]
  public void AVariablesText_IsReleasedWhenItGoes_AndALiteralNever()
  {
    var ir = Ir("\"a\" -> x\n{ x ++ \"b\" -> y\n  y >> print }\nx >> print");

    Assert.Contains("call void @fors_text_retain(", ir);
    Assert.Contains("call void @fors_text_release(", ir);
    Assert.DoesNotContain("@fors_text_release(ptr @text", ir);
    Assert.DoesNotContain("@fors_text_retain(ptr @text", ir);
    Assert.Contains("call void @fors_check_leaks()", ir);
  }

  // Lists

  [Fact]
  public void AListLiteral_IsMadeByTheRuntime_WithItsItemsWrittenInIt()
  {
    var ir = Ir("[5, 6] >> print");

    Assert.Contains("call ptr @fors_list_new(i64 0, i64 2)", ir);
    Assert.Contains("getelementptr inbounds %list, ptr", ir);
    Assert.Contains("store i64 6, ptr", ir);
    Assert.Contains("call void @fors_print_list(", ir);
    Assert.Contains("call void @fors_list_release(", ir);
  }

  [Theory]
  [InlineData("[true] >> print", "@fors_list_new(i64 1, i64 1)")]
  [InlineData("[\"a\"] >> print", "@fors_list_new(i64 2, i64 1)")]
  [InlineData("[[1]] >> print", "@fors_list_new(i64 3, i64 1)")]
  [InlineData("[] -> xs: [string]\nxs >> push(\"a\") >> print", "@fors_list_push_pointer(ptr")]
  [InlineData("[] -> xs: [bool]\nxs >> push(true) >> print", "@fors_list_push_value(ptr")]
  public void ALists_ItemsKind_IsToldToTheRuntime(string source, string expected)
  {
    Assert.Contains(expected, Ir(source));
  }

  [Fact]
  public void ALength_AndAnItem_AreReadFromTheListItself()
  {
    var ir = Ir("[1, 2] -> xs\n(xs >> get(1) ?? 0) + (xs >> length) >> print");

    Assert.Contains("getelementptr inbounds %list, ptr", ir);
    Assert.Contains("i32 1", ir);
    Assert.Contains("phi i64", ir);
    Assert.DoesNotContain("@fors_list_length", ir);
  }

  [Fact]
  public void AProgramsOwnErrors_ComeFirst()
  {
    Assert.Equal("'y' is not defined", Assert.Single(Pipeline.EmitLlvm("y >> print", "x.fors").Diagnostics).Message);
  }

  // Building and running

  public static TheoryData<string> Programs => new()
  {
    "fn fib(n: int): int { if n < 2 { n } else { fib(n - 1) + fib(n - 2) } }\n20 >> fib >> print",
    "0 -> mut i\n0 -> mut sum\nwhile i < 1000 {\n  sum + i % 7 => sum\n  i + 1 => i\n}\nsum >> print",
    "0 -> mut sum\n0..1000 >> for i { sum + i % 7 => sum }\nsum >> print",
    "fn step(sum: int, i: int): int { sum + i % 7 }\n0 -> mut sum\n0..100 >> for i { step(sum, i) => sum }\n"
    + "sum >> print",
    """
    fn is_even(n: int): bool { n % 2 == 0 }
    fn countdown(n: int) {
      n -> mut k
      while k > 0 {
        if k == 2 {
          k - 1 => k
          continue
        }
        k >> print
        k - 1 => k
      }
    }
    7 >> is_even >> print
    (is_even(4) && !is_even(3)) >> print
    (false || 1 < 2) >> print
    countdown(4)
    0 -> mut total
    1..=5 >> for i {
      if i == 4 { break }
      total + i => total
    }
    total >> print
    -(5 - 8) >> print
    (-7 / 2) >> print
    (-7 % 2) >> print
    (true < false) >> print
    """,
    "1 >> print\n9223372036854775807 + 1 >> print",
    "fn f(n: int): int { 10 / n }\n2 >> f >> print\n0 >> f >> print",
    "(-9223372036854775807 - 1) % -1 >> print",
    """
    "hello" >> print
    "héllo 👋" -> greeting
    greeting >> print
    greeting >> length >> print
    "" >> length >> print
    "a" ++ "b" ++ "c" >> print
    "tab\there, a \"quote\" and \\ \{braces\}" >> print
    "n = {6 * 7}, {true}, {-5} and {"x"}" >> print
    -9223372036854775807 - 1 >> string >> print
    ("ab" == "a" ++ "b") >> print
    ("ab" != "ab") >> print
    """,
    """
    fn shout(s: string): string { s ++ "!" }
    fn pick(yes: bool): string { if yes { "yes" } else { "no" } }
    "hi" >> shout >> print
    pick(false) >> print
    "" -> mut acc
    1..=3 >> for i { acc ++ "{i}," => acc }
    acc >> print
    acc >> length >> print
    """,
    "\"before\" >> print\n1 / 0 >> print",
    // every way a text's reference is taken and given up: loops left by
    // break and continue, returns from inside loops, borrowed parameters,
    // texts thrown away, blocks, an if without an else, reassignments
    """
    fn first_long(n: int): string {
      0 -> mut i
      while i < n {
        "word {i}" -> w
        if w >> length > 6 { return w }
        i + 1 => i
      }
      "none"
    }
    fn label(n: int): string {
      "n" -> prefix
      if n > 2 { return prefix ++ " big" }
      prefix ++ " small"
    }
    fn shout(s: string) { s ++ "!" >> print }
    fn same(s: string): string { s }
    "x" -> mut acc
    0..20 >> for i {
      "{i}" -> s
      if i % 3 == 0 { continue }
      if i > 10 { break }
      acc ++ s => acc
    }
    acc >> print
    first_long(20) >> print
    first_long(2) >> print
    label(1) >> print
    label(5) >> print
    shout("hey")
    "kept" -> kept
    kept >> same >> same >> print
    kept ++ "!"
    {
      "inner" -> t
      t ++ t
    } >> print
    if kept >> length > 0 { kept ++ "?" }
    0 -> mut k
    while k < 3 {
      "{k}" -> piece
      piece ++ piece
      k + 1 => k
    }
    ("a" ++ "b" == "ab") >> print
    "z" -> mut g
    "y" => g
    g ++ g => g
    g ++ g => g
    g >> print
    "{g}{g}" >> length >> print
    """,
    // lists of every kind of item, made, joined, pushed onto, read, compared,
    // looped over and printed as the VM prints them
    """
    fn total(xs: [int]): int {
      0 -> mut sum
      xs >> for x { sum + x => sum }
      sum
    }
    fn words(n: int): [string] {
      [] -> mut out: [string]
      0..n >> for i { out >> push("w{i}") => out }
      out
    }
    [1, 2, 3] -> xs
    xs >> print
    xs >> length >> print
    xs >> total >> print
    total([]) >> print
    xs ++ [4] >> print
    [] >> print
    xs >> push(9) >> print
    (xs >> get(1) ?? -1) >> print
    (xs >> get(7) ?? -1) >> print
    (xs >> get(-1) ?? -1) >> print
    words(3) >> print
    ["a \"q\"", "tab\t", "\{x}", "é 👋", "back\\slash"] >> print
    [true, false] >> print
    [[1, 2], [], [3]] >> print
    "list: {xs} and {["a"]}" >> print
    xs >> string >> length >> print
    (xs == [1, 2, 3]) >> print
    (xs != [1, 2]) >> print
    ([["a"], []] == [["a"], []]) >> print
    ([[1]] == [[2]]) >> print
    """,
    // lists holding lists and texts, through loops left by break, continue
    // and return, so every reference is given up
    """
    fn first_long(xs: [string]): string {
      xs >> for w {
        if w >> length > 2 { return w }
      }
      "none"
    }
    fn grid(size: int): [[int]] {
      [] -> mut rows: [[int]]
      0..size >> for row {
        [] -> mut line: [int]
        0..row >> for column { line >> push(column) => line }
        rows >> push(line) => rows
      }
      rows
    }
    ["a", "abc", "de"] >> first_long >> print
    ["a"] >> first_long >> print
    grid(4) -> g
    g >> print
    g >> for line {
      if line >> length == 0 { continue }
      if line >> length > 2 { break }
      line >> print
    }
    [["x", "y"], ["z"]] >> for pair {
      pair >> for w { w >> print }
    }
    ["kept"] -> mut held
    held >> push("more") => held
    held ++ held => held
    held >> print
    (g >> get(2) ?? []) >> print
    (g >> get(9) ?? [7]) >> print
    """,
    // lists whose items the checker infers, with no type written: from what
    // is pushed, from the other side of a join, from a return type
    """
    fn words(n: int): [string] {
      [] -> mut out
      0..n >> for i { out >> push("w{i}") => out }
      out
    }
    fn nothing_yet(): [int] { [] }
    [[1], []] -> nested
    nested >> print
    (if nested >> length > 1 { [] } else { [5] }) -> picked
    picked >> push(3) >> print
    words(2) >> print
    nothing_yet() >> length >> print
    [] -> mut grid
    grid >> push(["a"]) => grid
    grid >> push([]) => grid
    grid >> print
    """,
  };

  [Theory]
  [MemberData(nameof(Programs))]
  public void AProgram_PrintsWhatTheVmPrints(string source)
  {
    var path = Path.Combine(_folder, "program.fors");
    File.WriteAllText(path, source);
    var emitted = Pipeline.EmitLlvm(source, path);
    Assert.Empty(emitted.Diagnostics);
    if (!ToolsAreThere(RuntimeFunctionsCalled(emitted.Text)))
    {
      return;
    }

    var ir = Path.Combine(_folder, "program.ll");
    var executable = NativeBuild.ExecutableName(Path.Combine(_folder, "program"));
    File.WriteAllText(ir, emitted.Text);
    Assert.True(NativeBuild.TryLink(ir, executable, out var error), error);

    var vmOutput = new StringWriter { NewLine = "\n" };
    var vmErrors = Pipeline.Run(source, vmOutput, path: path);
    var (exitCode, output, errors) = Execute(executable);

    Assert.Equal(vmOutput.ToString(), output);
    var vmError = vmErrors.Select(e => $"{path}:{e.Span.Start.Line}:{e.Span.Start.Column}: error: {e.Message}\n");
    Assert.Equal(string.Concat(vmError), errors);
    Assert.Equal(vmErrors.Count == 0 ? 0 : 1, exitCode);
  }

  // Where `fors build --experimental-llvm` writes: as a .istapp would go,
  // without the extension (.exe on Windows), with the .ll beside it.

  private string InFolder(params string[] parts) => Path.Combine([_folder, .. parts]);

  private static int Invoke(params string[] args)
  {
    var result = new Fors.Cli.Commands.ForsCommand().Parse(args);
    Assert.Empty(result.Errors);
    return result.Invoke();
  }

  private void WriteProject()
  {
    File.WriteAllText(InFolder("fors.project"), "Project(name: \"demo\")");
    File.WriteAllText(InFolder("main.fors"), "6 * 7 >> print");
  }

  [Fact]
  public void InAProject_TheMainFile_IsBuiltAsTheProjectsName()
  {
    if (!ToolsAreThere())
    {
      return;
    }

    WriteProject();

    Assert.Equal(ExitCode.Success, Invoke("build", "--experimental-llvm", InFolder("main.fors")));
    var executable = NativeBuild.ExecutableName(InFolder("build", "demo"));
    Assert.True(File.Exists(InFolder("build", "demo.ll")));
    Assert.Equal((0, "42\n", ""), Execute(executable));
    Assert.False(File.Exists(InFolder("main.ll")));
    Assert.False(File.Exists(NativeBuild.ExecutableName(InFolder("main"))));
  }

  [Fact]
  public void InAProject_AnotherFile_IsBuiltAtItsPathInsideTheBuildFolder()
  {
    if (!ToolsAreThere())
    {
      return;
    }

    WriteProject();
    Directory.CreateDirectory(InFolder("tools"));
    File.WriteAllText(InFolder("tools", "gen.fors"), "1 >> print");

    Assert.Equal(ExitCode.Success, Invoke("build", "--experimental-llvm", InFolder("tools", "gen.fors")));
    Assert.True(File.Exists(InFolder("build", "tools", "gen.ll")));
    Assert.Equal((0, "1\n", ""), Execute(NativeBuild.ExecutableName(InFolder("build", "tools", "gen"))));
  }

  [Fact]
  public void InAProject_AFileNamedLikeTheProject_IsRefused()
  {
    WriteProject();
    File.WriteAllText(InFolder("demo.fors"), "1 >> print");

    Assert.Equal(ExitCode.Failure, Invoke("build", "--experimental-llvm", InFolder("demo.fors")));
    Assert.False(Directory.Exists(InFolder("build")));
  }

  [Fact]
  public void OutsideAProject_TheExecutable_IsNextToTheSource()
  {
    if (!ToolsAreThere())
    {
      return;
    }

    File.WriteAllText(InFolder("alone.fors"), "2 >> print");

    Assert.Equal(ExitCode.Success, Invoke("build", "--experimental-llvm", InFolder("alone.fors")));
    Assert.True(File.Exists(InFolder("alone.ll")));
    Assert.Equal((0, "2\n", ""), Execute(NativeBuild.ExecutableName(InFolder("alone"))));
    Assert.False(Directory.Exists(InFolder("build")));
  }

  [Fact]
  public void WithAnOutput_TheExecutable_IsWhereItSays()
  {
    if (!ToolsAreThere())
    {
      return;
    }

    WriteProject();

    Assert.Equal(ExitCode.Success,
      Invoke("build", "--experimental-llvm", InFolder("main.fors"), "-o", InFolder("answer")));
    Assert.True(File.Exists(InFolder("answer.ll")));
    Assert.Equal((0, "42\n", ""), Execute(NativeBuild.ExecutableName(InFolder("answer"))));
    Assert.False(Directory.Exists(InFolder("build")));
  }

  // The runtime counts the texts it makes and frees, and with
  // FORS_CHECK_LEAKS set, ends a program that leaves any alive with an
  // error (the programs above all run with it set, so each frees all).
  [Fact]
  public void TheLeakCheck_FindsATextNeverFreed()
  {
    if (!ToolsAreThere("fors_text_from_int", "fors_check_leaks"))
    {
      return;
    }

    var ir = Path.Combine(_folder, "leak.ll");
    File.WriteAllText(ir, """
      declare ptr @fors_text_from_int(i64)
      declare void @fors_check_leaks()
      define i32 @main() {
        %t = call ptr @fors_text_from_int(i64 1)
        call void @fors_check_leaks()
        ret i32 0
      }
      """);
    var executable = NativeBuild.ExecutableName(Path.Combine(_folder, "leak"));
    Assert.True(NativeBuild.TryLink(ir, executable, out var error), error);

    Assert.Equal((1, "", "fors: 1 object was never freed\n"), Execute(executable));
  }

  // The runtime's functions the IR calls.
  private static string[] RuntimeFunctionsCalled(string ir) =>
  [
    .. System.Text.RegularExpressions.Regex.Matches(ir, @"call [^@]*@(fors_\w+)\(")
      .Select(m => m.Groups[1].Value)
      .Distinct(),
  ];

  // clang, cargo and a runtime that defines what the compiled code calls
  // (by default what every program calls; text needs more).
  private static bool ToolsAreThere(params string[] needed)
  {
    if (needed.Length == 0)
    {
      needed = ["fors_set_file", "fors_print_int", "fors_print_bool", "fors_fail"];
    }

    if (!NativeBuild.IsSupported || NativeBuild.FindRuntime() is not { } runtime)
    {
      return false;
    }

    try
    {
      if (Execute("clang", "--version").ExitCode != 0
          || Execute("cargo", "build", "--release", "--quiet", "--manifest-path",
            Path.Combine(runtime, "Cargo.toml")).ExitCode != 0)
      {
        return false;
      }
    }
    catch (System.ComponentModel.Win32Exception)
    {
      return false;
    }

    var library = File.ReadAllText(NativeBuild.RuntimeLibrary(runtime));
    return needed.All(library.Contains);
  }

  private static (int ExitCode, string Output, string Errors) Execute(string program, params string[] arguments)
  {
    // The runtime writes UTF-8; Windows would read it in the console's code
    // page otherwise.
    var start = new ProcessStartInfo(program)
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardOutputEncoding = System.Text.Encoding.UTF8,
      StandardErrorEncoding = System.Text.Encoding.UTF8,
      Environment = { ["FORS_CHECK_LEAKS"] = "1" },
    };
    foreach (var argument in arguments)
    {
      start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start)!;
    var output = process.StandardOutput.ReadToEndAsync();
    var errors = process.StandardError.ReadToEnd();
    process.WaitForExit();
    return (process.ExitCode, output.Result, errors);
  }
}
