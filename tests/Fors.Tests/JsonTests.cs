namespace Fors.Tests;

// std.json, written in Fors: its own tests are Fors tests next to the
// example (examples/json/json.tests.fors), run here through Pipeline.Test,
// plus what the C# side can check better.
public class JsonTests
{
  private static string ExampleFile(string name) =>
    Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "json", name);

  private static string Run(string source)
  {
    var output = new StringWriter { NewLine = "\n" };
    var diagnostics = Pipeline.Run(source, output);
    Assert.Empty(diagnostics);
    return output.ToString();
  }

  [Fact]
  public void TheFormsTests_AllPass()
  {
    var path = ExampleFile("json.tests.fors");
    var result = Pipeline.Test(File.ReadAllText(path), path);
    Assert.Empty(result.Diagnostics);
    Assert.Empty(result.Warnings);
    Assert.NotEmpty(result.Tests);
    Assert.All(result.Tests, test => Assert.True(test.Passed,
      $"{test.Name}: {test.Failure?.Message} expected {test.Expected} actual {test.Actual}"));
  }

  [Fact]
  public void ItWorksWithoutAUse_ByItsFullPath()
  {
    Assert.Equal("[1,2]\n", Run("\"[1, 2]\" >> std.json.parse ?>> std.json.stringify ?? \"\" >> print"));
  }

  [Fact]
  public void ItsTypeAndCases_CanBeBroughtIn()
  {
    Assert.Equal("Array([Int(1), Text(\"a\")])\n",
      Run("use std.json.Json\nArray([Int(1), Text(\"a\")]) -> value\nvalue >> print"));
  }

  // A Fors string literal holding `text` as it is.
  private static string Literal(string text) =>
    "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("{", "\\{").Replace("\n", "\\n") + "\"";

  [Fact]
  public void WhatPythonWrites_ReadsBack()
  {
    // Python's json.dumps({"b": [1, 2.5, None, True], "a": "é\n"})
    const string python = """{"b": [1, 2.5, null, true], "a": "\u00e9\n"}""";
    Assert.Equal("{\"a\":\"é\\n\",\"b\":[1,2.5,null,true]}\n",
      Run($"{Literal(python)} >> std.json.parse ?>> std.json.stringify ?? \"\" >> print"));
  }

  [Fact]
  public void ALargeDocument_RoundTrips()
  {
    var items = string.Join(", ", Enumerable.Range(0, 2000).Select(i => $$"""{"id": {{i}}, "name": "item {{i}}"}"""));
    var source = $"{Literal($"[{items}]")} -> text\n"
                 + "text >> std.json.parse -> parsed\n"
                 + "parsed ?>> std.json.stringify ?>> std.json.parse >> then again { again == parsed } >> print\n"
                 + "parsed ?? std.json.Null >> std.json.as_array ?>> length ?? 0 >> print";
    Assert.Equal("true\n2000\n", Run(source));
  }

  [Fact]
  public void DeepNesting_Parses()
  {
    var depth = 500;
    var text = new string('[', depth) + new string(']', depth);
    Assert.Equal("true\n", Run($"\"{text}\" >> std.json.parse >> then r {{ r ?>> std.json.stringify == Ok(\"{text}\") }} >> print"));
  }
}
