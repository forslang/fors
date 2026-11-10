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
      WriteHeader(writer, sourceName);
      WriteChunk(writer, chunk);
    }

    return stream.ToArray();
  }

  private static void WriteHeader(BinaryWriter writer, string sourceName)
  {
    writer.Write(BytecodeFormat.MagicBytes);
    writer.Write(BytecodeFormat.Version);
    writer.Write(Builtins.Functions.Count);
    foreach (var func in Builtins.Functions)
    {
      writer.Write(func.FullPath);
    }

    writer.Write(sourceName);
  }

  private static void WriteChunk(BinaryWriter writer, Chunk chunk)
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
      WritePosition(writer, span.Start);
      WritePosition(writer, span.End);
    }

    writer.Write(chunk.Constants.Count);
    foreach (var constant in chunk.Constants)
    {
      WriteConstant(writer, constant);
    }
  }

  private static void WritePosition(BinaryWriter writer, Position position)
  {
    writer.Write(position.Index);
    writer.Write(position.Line);
    writer.Write(position.Column);
  }

  private static void WriteConstant(BinaryWriter writer, Value constant)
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
        writer.Write((byte)BytecodeFormat.ConstantTag.Function);
        writer.Write(func.Name);
        writer.Write(func.Arity);
        WriteChunk(writer, func.Chunk);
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
      default:
        throw new UnreachableException($"unhandled constant kind {constant.Kind.Name()}");
    }
  }
}
