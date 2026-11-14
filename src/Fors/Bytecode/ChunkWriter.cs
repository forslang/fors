using System.Diagnostics;
using Fors.Runtime;

namespace Fors.Bytecode;

internal static class ChunkWriter
{
  public static byte[] Write(Chunk chunk, string sourceName)
  {
    var stream = new MemoryStream();
    using (var writer = new BinaryWriter(stream))
    {
      // The files the spans point into (modules), written once and referred
      // to by index from each position; -1 is the file being built.
      var files = new Dictionary<string, int>();
      CollectFiles(chunk, files);
      WriteHeader(writer, sourceName, chunk.ProjectFolder, files);
      WriteChunk(writer, chunk, files, new Dictionary<FunctionObject, int>(ReferenceEqualityComparer.Instance));
    }

    return stream.ToArray();
  }

  private static void CollectFiles(Chunk chunk, Dictionary<string, int> files)
  {
    foreach (var span in chunk.Spans)
    {
      foreach (var file in new[] { span.Start.File, span.End.File })
      {
        if (file is not null)
        {
          files.TryAdd(file, files.Count);
        }
      }
    }

    foreach (var constant in chunk.Constants.Where(c => c.IsFunction))
    {
      CollectFiles(constant.AsFunction.Chunk, files);
    }
  }

  private static void WriteHeader(BinaryWriter writer, string sourceName, string? projectFolder,
    Dictionary<string, int> files)
  {
    writer.Write(BytecodeFormat.MagicBytes);
    writer.Write(BytecodeFormat.Version);
    writer.Write(Builtins.Functions.Count);
    foreach (var func in Builtins.Functions)
    {
      writer.Write(func.FullPath);
    }

    writer.Write(sourceName);
    writer.Write(projectFolder ?? "");
    writer.Write(files.Count);
    foreach (var file in files.OrderBy(f => f.Value).Select(f => f.Key))
    {
      writer.Write(file);
    }
  }

  // written: each function written so far, by the number it was written as,
  // so one used in several places is written once and referred to after.
  private static void WriteChunk(BinaryWriter writer, Chunk chunk, Dictionary<string, int> files,
    Dictionary<FunctionObject, int> written)
  {
    writer.Write(chunk.GlobalCount);
    writer.Write(chunk.Instructions.Count);
    for (var i = 0; i < chunk.Instructions.Count; i++)
    {
      var instruction = chunk.Instructions[i];
      var span = chunk.Spans[i];
      if ((int)instruction.Op > byte.MaxValue)
      {
        throw new UnreachableException($"opcode {instruction.Op} doesn't fit in a byte");
      }

      writer.Write((byte)instruction.Op);
      writer.Write(instruction.Operand);
      WritePosition(writer, span.Start, files);
      WritePosition(writer, span.End, files);
    }

    writer.Write(chunk.Constants.Count);
    foreach (var constant in chunk.Constants)
    {
      WriteConstant(writer, constant, files, written);
    }
  }

  private static void WritePosition(BinaryWriter writer, Position position, Dictionary<string, int> files)
  {
    writer.Write(position.Index);
    writer.Write(position.Line);
    writer.Write(position.Column);
    writer.Write(position.File is { } file ? files[file] : -1);
  }

  private static void WriteConstant(BinaryWriter writer, Value constant, Dictionary<string, int> files,
    Dictionary<FunctionObject, int> written)
  {
    switch (constant.Kind)
    {
      case ValueKind.None:
        writer.Write((byte)BytecodeFormat.ConstantTag.None);
        break;
      case ValueKind.Int:
        writer.Write((byte)BytecodeFormat.ConstantTag.Int);
        writer.Write(constant.AsInt);
        break;
      case ValueKind.Float:
        writer.Write((byte)BytecodeFormat.ConstantTag.Float);
        writer.Write(constant.AsFloat);
        break;
      case ValueKind.Bool:
        writer.Write((byte)BytecodeFormat.ConstantTag.Bool);
        writer.Write(constant.AsBool);
        break;
      case ValueKind.String:
        writer.Write((byte)BytecodeFormat.ConstantTag.String);
        writer.Write(constant.AsString);
        break;
      case ValueKind.Function:
      {
        var func = constant.AsFunction;
        // One function in several places (a case used as a function value)
        // stays one function, equal to itself, when read back.
        if (written.TryGetValue(func, out var number))
        {
          writer.Write((byte)BytecodeFormat.ConstantTag.FunctionReference);
          writer.Write(number);
          break;
        }

        written[func] = written.Count;
        writer.Write((byte)BytecodeFormat.ConstantTag.Function);
        writer.Write(func.Name);
        writer.Write(func.Arity);
        WriteChunk(writer, func.Chunk, files, written);
        break;
      }
      case ValueKind.StructCreation:
      {
        var creation = constant.AsStructCreation;
        writer.Write((byte)BytecodeFormat.ConstantTag.StructCreation);
        writer.Write(creation.Shape.Name);
        writer.Write(creation.Shape.FieldNames.Count);
        foreach (var field in creation.Shape.FieldNames)
        {
          writer.Write(field);
        }

        writer.Write(creation.Slots.Count);
        foreach (var slot in creation.Slots)
        {
          writer.Write(slot);
        }

        break;
      }
      case ValueKind.EnumCase:
      {
        var shape = constant.AsEnumCase;
        writer.Write((byte)(shape.ValueNames is null
          ? BytecodeFormat.ConstantTag.EnumCase
          : BytecodeFormat.ConstantTag.NamedEnumCase));
        writer.Write(shape.EnumName);
        writer.Write(shape.Name);
        writer.Write(shape.Index);
        writer.Write(shape.Arity);
        if (shape.ValueNames is { } names)
        {
          foreach (var valueName in names)
          {
            writer.Write(valueName);
          }
        }

        break;
      }
      default:
        throw new UnreachableException($"unhandled constant kind {constant.Kind.Name()}");
    }
  }
}
