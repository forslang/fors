using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Fors.Runtime;

namespace Fors.Bytecode;

internal static class ChunkReader
{
  public static bool TryRead(byte[] bytes, [NotNullWhen(true)] out Chunk? chunk,
    [NotNullWhen(true)] out string? sourceName,
    [NotNullWhen(false)] out string? error)
  {
    var stream = new MemoryStream(bytes);
    using var reader = new BinaryReader(stream);
    try
    {
      (sourceName, var projectFolder, var files) = ReadHeader(reader);
      chunk = ReadChunk(reader, files, []);
      chunk.ProjectFolder = projectFolder;

      if (stream.Position != stream.Length)
      {
        throw new BadFileException("the file has unexpected data at the end");
      }
      
      ChunkVerifier.Verify(chunk);
      
      error = null;
      return true;
    }
    catch (Exception ex) when (ex is BadFileException or EndOfStreamException or FormatException)
    {
      chunk = null;
      sourceName = null;
      error = ex switch
      {
        BadFileException badFileException => badFileException.Message,
        EndOfStreamException => "the file is incomplete",
        FormatException => "the file is damaged",
        _ => throw new UnreachableException()
      };

      return false;
    }
  }

  private static (string SourceName, string? ProjectFolder, string[] Files) ReadHeader(BinaryReader reader)
  {
    var magic = reader.ReadBytes(BytecodeFormat.MagicBytes.Length);
    if (!BytecodeFormat.MagicBytes.SequenceEqual(magic))
    {
      throw new BadFileException("not a Fors bytecode file");
    }

    var version = reader.ReadInt32();
    if (version != BytecodeFormat.Version)
    {
      throw new BadFileException(
        $"built with another version of Fors (format {version}, expected {BytecodeFormat.Version})");
    }

    var builtinCount = reader.ReadInt32();
    if (builtinCount != Builtins.Functions.Count)
    {
      throw new BadFileException("built with different built-ins, build it again");
    }

    for (var i = 0; i < builtinCount; i++)
    {
      var name = reader.ReadString();
      var builtinName = Builtins.Functions[i].FullPath;
      if (name != builtinName)
      {
        throw new BadFileException("built with different built-ins, build it again");
      }
    }

    var sourceName = reader.ReadString();
    var projectFolder = reader.ReadString() is { Length: > 0 } folder ? folder : null;
    var files = new string[ReadCount(reader)];
    for (var i = 0; i < files.Length; i++)
    {
      files[i] = reader.ReadString();
    }

    return (sourceName, projectFolder, files);
  }

  // read: each function read so far, by its number, for a reference to it.
  private static Chunk ReadChunk(BinaryReader reader, string[] files, List<FunctionObject?> read)
  {
    var chunk = new Chunk { GlobalCount = reader.ReadInt32() };
    var instructionCount = reader.ReadInt32();
    for (var i = 0; i < instructionCount; i++)
    {
      var op = (OpCode)reader.ReadByte();
      if (!Enum.IsDefined(op))
      {
        throw new BadFileException("unknown instruction");
      }

      var operand = reader.ReadInt32();
      var span = new Span(
        ReadPosition(reader, files),
        ReadPosition(reader, files)
      );

      chunk.Add(op, span, operand);
    }

    var constantCount = reader.ReadInt32();
    for (var i = 0; i < constantCount; i++)
    {
      chunk.AddConstant(ReadConstant(reader, files, read));
    }

    return chunk;
  }

  // A position's file is an index into the file table; -1 is the file built.
  private static Position ReadPosition(BinaryReader reader, string[] files)
  {
    var position = new Position(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
    var file = reader.ReadInt32();
    // Lines and columns count from 1; line 0 is only a hidden span's (0:0).
    var hidden = position is { Index: 0, Line: 0, Column: 0 };
    if (file < -1 || file >= files.Length || position.Index < 0
        || (!hidden && (position.Line < 1 || position.Column < 1)))
    {
      throw new BadFileException("the file is damaged");
    }

    return file < 0 ? position : position with { File = files[file] };
  }

  // A count of items to read: never negative or more than the bytes left.
  private static int ReadCount(BinaryReader reader)
  {
    var count = reader.ReadInt32();
    if (count < 0 || count > reader.BaseStream.Length - reader.BaseStream.Position)
    {
      throw new BadFileException("the file is damaged");
    }

    return count;
  }

  private static Value ReadConstant(BinaryReader reader, string[] files, List<FunctionObject?> read)
  {
    var tag = (BytecodeFormat.ConstantTag)reader.ReadByte();
    switch (tag)
    {
      case BytecodeFormat.ConstantTag.None:
        return Value.None;
      case BytecodeFormat.ConstantTag.Int:
        return Value.Int(reader.ReadInt64());
      case BytecodeFormat.ConstantTag.Float:
        return Value.Float(reader.ReadDouble());
      case BytecodeFormat.ConstantTag.Bool:
        return Value.Bool(reader.ReadBoolean());
      case BytecodeFormat.ConstantTag.String:
        return Value.String(reader.ReadString());
      case BytecodeFormat.ConstantTag.Function:
      {
        var name = reader.ReadString();
        var arity = reader.ReadInt32();
        // numbered before its chunk, as the writer numbers them
        var number = read.Count;
        read.Add(null);
        var chunk = ReadChunk(reader, files, read);
        var function = new FunctionObject(name, arity, chunk);
        read[number] = function;
        return Value.Function(function);
      }
      case BytecodeFormat.ConstantTag.FunctionReference:
      {
        var number = reader.ReadInt32();
        if (number < 0 || number >= read.Count || read[number] is not { } function)
        {
          throw new BadFileException("the file is damaged");
        }

        return Value.Function(function);
      }
      case BytecodeFormat.ConstantTag.StructCreation:
      {
        var name = reader.ReadString();
        var fields = new string[ReadCount(reader)];
        for (var i = 0; i < fields.Length; i++)
        {
          fields[i] = reader.ReadString();
        }

        var slots = new int[ReadCount(reader)];
        for (var i = 0; i < slots.Length; i++)
        {
          slots[i] = reader.ReadInt32();
        }

        return Value.StructCreation(new StructCreation(new StructShape(name, fields), slots));
      }
      case BytecodeFormat.ConstantTag.EnumCase or BytecodeFormat.ConstantTag.NamedEnumCase:
      {
        var enumName = reader.ReadString();
        var name = reader.ReadString();
        var index = reader.ReadInt32();
        var arity = reader.ReadInt32();
        if (index < 0 || arity < 0)
        {
          throw new BadFileException("the file is damaged");
        }

        string[]? valueNames = null;
        if (tag == BytecodeFormat.ConstantTag.NamedEnumCase)
        {
          // a name is at least a byte, so a count past the file is damage
          if (arity > reader.BaseStream.Length - reader.BaseStream.Position)
          {
            throw new BadFileException("the file is damaged");
          }

          valueNames = new string[arity];
          for (var i = 0; i < arity; i++)
          {
            valueNames[i] = reader.ReadString();
          }
        }

        return Value.EnumCase(new EnumCaseShape(enumName, name, index, arity, valueNames));
      }
      default:
        throw new BadFileException("unknown constant");
    }
  }
}
