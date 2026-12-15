using System.Text;
using Fors.Runtime;
using Fors.Syntax;

namespace Fors;

// Comptime results kept between builds: a file per program, named by a
// hash of every source it compiles (the program's, its modules', the
// standard library's), the Fors build and the folder it was built from.
// It holds what each comptime expression gave and printed, and what the
// run read from outside (files, folders, environment variables) with what
// it found; it is used only while those still read the same. A run that
// read the clock, or whose values hold functions, isn't kept.
public static partial class Pipeline
{
  // Where results are kept (the CLI sets it); null keeps none.
  public static string? ComptimeCacheFolder { get; set; }

  // Whether comptime code runs even when the cache has its results
  // (`--rebuild`), which are kept again.
  public static bool IgnoreComptimeCache { get; set; }

  // A folder for this thread only, over the one above (for tests).
  [ThreadStatic] internal static string? ThreadComptimeCacheFolder;

  // The configuration programs are compiled in, "debug" or "release", which
  // std.project.configuration gives: set by the CLI from -c for the thread
  // running its command (so tests running side by side don't share it),
  // "debug" on any other.
  public static string BuildConfiguration
  {
    get => _buildConfiguration ?? "debug";
    set => _buildConfiguration = value;
  }

  [ThreadStatic] private static string? _buildConfiguration;

  private const string ComptimeCacheMagic = "fors-comptime-1";

  private static readonly Lazy<string> StandardLibraryHash = new(() =>
  {
    var text = new StringBuilder();
    if (Directory.Exists(StandardLibraryFolder))
    {
      foreach (var file in Directory.EnumerateFiles(StandardLibraryFolder, "*.fors", SearchOption.AllDirectories)
                 .Order(StringComparer.Ordinal))
      {
        text.Append(file).Append('\0').Append(File.ReadAllText(file)).Append('\0');
      }
    }

    return ComptimeInputs.Hash(text.ToString());
  });

  private static string? ComptimeCacheFile(string source, string? path, IEnumerable<LoadedModule> modules)
  {
    if ((ThreadComptimeCacheFolder ?? ComptimeCacheFolder) is not { } folder)
    {
      return null;
    }

    var text = new StringBuilder();
    text.Append(ComptimeCacheMagic).Append('\0')
      .Append(typeof(Pipeline).Assembly.ManifestModule.ModuleVersionId).Append('\0')
      .Append(StandardLibraryHash.Value).Append('\0')
      .Append(BuildConfiguration).Append('\0')
      .Append(Environment.CurrentDirectory).Append('\0')
      .Append(path).Append('\0').Append(source);
    foreach (var module in modules)
    {
      text.Append('\0').Append(module.Path).Append('\0').Append(module.File).Append('\0').Append(module.Source);
    }

    return Path.Combine(folder, ComptimeInputs.Hash(text.ToString()) + ".bin");
  }

  private static bool TryLoadComptime(string file, int count, out Value[] values, out Dictionary<int, string> printed)
  {
    values = [];
    printed = [];
    try
    {
      if (!File.Exists(file))
      {
        return false;
      }

      using var reader = new BinaryReader(File.OpenRead(file), Encoding.UTF8);
      if (reader.ReadString() != ComptimeCacheMagic || reader.ReadInt32() != count)
      {
        return false;
      }

      var read = new List<(string Kind, string Key, string Fact)>();
      for (var facts = reader.ReadInt32(); facts > 0; facts--)
      {
        var kind = reader.ReadString();
        var key = reader.ReadString();
        var fact = reader.ReadString();
        if (ComptimeInputs.Fact(kind, key) != fact)
        {
          return false;
        }

        read.Add((kind, key, fact));
      }

      for (var n = reader.ReadInt32(); n > 0; n--)
      {
        var id = reader.ReadInt32();
        printed[id] = reader.ReadString();
      }

      values = new Value[count];
      for (var i = 0; i < count; i++)
      {
        values[i] = ReadValue(reader);
      }

      NoteComptimeReads(read.Select(r => (r.Kind, r.Key)));
      NoteBuildFacts(read, unrepeatable: false);
      return true;
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or EndOfStreamException
                                        or InvalidDataException or FormatException)
    {
      return false;
    }
  }

  private static void SaveComptime(string file, IReadOnlyList<Value> values, ComptimeInputs inputs,
    Dictionary<int, string> printed)
  {
    if (inputs.Unrepeatable)
    {
      return;
    }

    var bytes = new MemoryStream();
    using (var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true))
    {
      writer.Write(ComptimeCacheMagic);
      writer.Write(values.Count);
      writer.Write(inputs.Facts.Count);
      foreach (var ((kind, key), fact) in inputs.Facts)
      {
        writer.Write(kind);
        writer.Write(key);
        writer.Write(fact);
      }

      writer.Write(printed.Count);
      foreach (var (id, text) in printed)
      {
        writer.Write(id);
        writer.Write(text);
      }

      if (!values.All(value => WriteValue(writer, value)))
      {
        return;
      }
    }

    try
    {
      Directory.CreateDirectory(Path.GetDirectoryName(file)!);
      var temporary = $"{file}.{Environment.ProcessId}.tmp";
      File.WriteAllBytes(temporary, bytes.ToArray());
      File.Move(temporary, file, overwrite: true);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
      // a cache that can't be written is simply not kept
    }
  }

  // A value as bytes, or false for one that can't be kept (a function).
  private static bool WriteValue(BinaryWriter writer, Value value)
  {
    switch (value)
    {
      case { IsNone: true }:
        writer.Write((byte)0);
        return true;
      case { IsInt: true }:
        writer.Write((byte)1);
        writer.Write(value.AsInt);
        return true;
      case { IsFloat: true }:
        writer.Write((byte)2);
        writer.Write(value.AsFloat);
        return true;
      case { IsBool: true }:
        writer.Write((byte)3);
        writer.Write(value.AsBool);
        return true;
      case { IsString: true }:
        writer.Write((byte)4);
        writer.Write(value.AsString);
        return true;
      case { IsBytes: true }:
        writer.Write((byte)12);
        writer.Write(value.AsBytes.Length);
        writer.Write(value.AsBytes);
        return true;
      case { IsRange: true }:
        writer.Write((byte)5);
        writer.Write(value.AsRange.Start);
        writer.Write(value.AsRange.End);
        return true;
      case { IsList: true }:
        writer.Write((byte)6);
        return WriteAll(writer, value.AsList.ToArray());
      case { IsTuple: true }:
        writer.Write((byte)7);
        return WriteAll(writer, [.. value.AsTuple]);
      case { IsSet: true }:
        writer.Write((byte)8);
        return WriteAll(writer, [.. value.AsSet]);
      case { IsMap: true }:
        writer.Write((byte)9);
        return WriteAll(writer, [.. value.AsMap.SelectMany(entry => new[] { entry.Key, entry.Value })]);
      case { IsStruct: true }:
      {
        var made = value.AsStruct;
        writer.Write((byte)10);
        writer.Write(made.Shape.Name);
        writer.Write(made.Shape.FieldNames.Count);
        foreach (var name in made.Shape.FieldNames)
        {
          writer.Write(name);
        }

        return WriteAll(writer, [.. made.Fields]);
      }
      case { IsVariant: true }:
      {
        var shape = value.AsVariant.Shape;
        writer.Write((byte)11);
        writer.Write(shape.EnumName);
        writer.Write(shape.Name);
        writer.Write(shape.Index);
        writer.Write(shape.Arity);
        writer.Write(shape.ValueNames is null ? -1 : shape.ValueNames.Count);
        foreach (var name in shape.ValueNames ?? [])
        {
          writer.Write(name);
        }

        return WriteAll(writer, [.. value.AsVariant.Values]);
      }
      default:
        return false;
    }
  }

  private static bool WriteAll(BinaryWriter writer, IReadOnlyList<Value> values)
  {
    writer.Write(values.Count);
    return values.All(value => WriteValue(writer, value));
  }

  private static Value ReadValue(BinaryReader reader)
  {
    switch (reader.ReadByte())
    {
      case 0:
        return Value.None;
      case 1:
        return Value.Int(reader.ReadInt64());
      case 2:
        return Value.Float(reader.ReadDouble());
      case 3:
        return Value.Bool(reader.ReadBoolean());
      case 4:
        return Value.String(reader.ReadString());
      case 5:
        return Value.Range(reader.ReadInt64(), reader.ReadInt64());
      case 6:
        return Value.List(ReadAll(reader));
      case 7:
        return Value.Tuple(ReadAll(reader));
      case 8:
        return Value.Set(ValueSet.From(ReadAll(reader)));
      case 9:
      {
        var items = ReadAll(reader);
        var map = Value.EmptyMap.AsMap;
        for (var i = 0; i + 1 < items.Length; i += 2)
        {
          map = map.SetItem(items[i], items[i + 1]);
        }

        return Value.Map(map);
      }
      case 10:
      {
        var name = reader.ReadString();
        var names = new string[reader.ReadInt32()];
        for (var i = 0; i < names.Length; i++)
        {
          names[i] = reader.ReadString();
        }

        return Value.Struct(new StructShape(name, names), ReadAll(reader));
      }
      case 11:
      {
        var enumName = reader.ReadString();
        var name = reader.ReadString();
        var index = reader.ReadInt32();
        var arity = reader.ReadInt32();
        var count = reader.ReadInt32();
        string[]? names = count < 0 ? null : new string[count];
        for (var i = 0; i < count; i++)
        {
          names![i] = reader.ReadString();
        }

        return Value.Variant(new EnumCaseShape(enumName, name, index, arity, names), ReadAll(reader));
      }
      case 12:
        return Value.Bytes(reader.ReadBytes(reader.ReadInt32()));
      default:
        throw new InvalidDataException("unknown value");
    }
  }

  private static Value[] ReadAll(BinaryReader reader)
  {
    var values = new Value[reader.ReadInt32()];
    for (var i = 0; i < values.Length; i++)
    {
      values[i] = ReadValue(reader);
    }

    return values;
  }
}
