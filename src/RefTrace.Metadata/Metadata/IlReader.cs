using System.Buffers.Binary;
using System.Reflection.Metadata;

namespace RefTrace.Metadata;

internal enum IlOperandKind
{
    None,
    Method,
    Field,
    Type,
    Token,
    String,
    Unsafe
}

internal sealed record IlInstruction(int Offset, ILOpCode Instruction, IlOperandKind Kind, int Token);

internal sealed record IlCall(int Offset, ILOpCode Instruction, int Token);

// One decoded instruction. Operand is the token, the variable index, the constant's low bits, or for a branch the
// absolute target offset; Targets holds the absolute targets of a switch.
internal readonly record struct IlOperation(int Offset, ILOpCode Code, int Operand, int[]? Targets);

internal static class IlReader
{
    private const ushort ValidFlag = 1;
    private const ushort BranchFlag = 1 << 8;

    private static readonly ushort[] SingleByteTable = BuildTable(twoByte: false);
    private static readonly ushort[] TwoByteTable = BuildTable(twoByte: true);

    private static ushort[] BuildTable(bool twoByte)
    {
        var table = new ushort[256];
        foreach (var op in Enum.GetValues<ILOpCode>())
        {
            var code = (int)op;
            int index;
            if (twoByte)
            {
                if ((code & 0xff00) != 0xfe00) continue;
                index = code & 0xff;
            }
            else
            {
                if ((code & ~0xff) != 0) continue;
                index = code;
            }
            var size = OperandSize(code);
            var kind = (int)ClassifyOperand(code);
            var branch = IsBranch(code) ? BranchFlag : (ushort)0;
            table[index] = (ushort)(ValidFlag | (size << 1) | (kind << 5) | branch);
        }
        return table;
    }

    public static IReadOnlyList<IlCall> Calls(ReadOnlySpan<byte> bytes)
    {
        var calls = new List<IlCall>();
        var position = 0;
        while (position < bytes.Length)
        {
            var offset = position;
            var info = ReadOp(bytes, ref position, offset, out var code);
            if (code == 0x45)
            {
                SkipSwitch(bytes, ref position, offset);
                continue;
            }
            var size = (info >> 1) & 0xf;
            Require(bytes, position, size);
            var kind = (IlOperandKind)((info >> 5) & 0x7);
            if (kind == IlOperandKind.Method)
                calls.Add(new(offset, (ILOpCode)code, BinaryPrimitives.ReadInt32LittleEndian(bytes[position..])));
            position += size;
        }
        return calls;
    }

    public static IReadOnlyList<IlInstruction> Read(ReadOnlySpan<byte> bytes)
    {
        var instructions = new List<IlInstruction>();
        var position = 0;
        while (position < bytes.Length)
        {
            var offset = position;
            var info = ReadOp(bytes, ref position, offset, out var code);
            if (code == 0x45)
            {
                SkipSwitch(bytes, ref position, offset);
                continue;
            }
            var size = (info >> 1) & 0xf;
            Require(bytes, position, size);
            var kind = (IlOperandKind)((info >> 5) & 0x7);
            if (kind != IlOperandKind.None)
                instructions.Add(new(offset, (ILOpCode)code, kind, kind == IlOperandKind.Unsafe ? 0 : BinaryPrimitives.ReadInt32LittleEndian(bytes[position..])));
            position += size;
        }
        return instructions;
    }

    public static IReadOnlyList<IlOperation> Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return [];
        var operations = new List<IlOperation>(bytes.Length / 2);
        var position = 0;
        while (position < bytes.Length)
        {
            var offset = position;
            var info = ReadOp(bytes, ref position, offset, out var code);
            var instruction = (ILOpCode)code;
            if (code == 0x45)
            {
                Require(bytes, position, 4);
                var count = BinaryPrimitives.ReadInt32LittleEndian(bytes[position..]);
                position += 4;
                if (count < 0 || count > (bytes.Length - position) / 4)
                    throw new BadImageFormatException($"Invalid switch operand at IL_{offset:x4}.");
                var targets = new int[count];
                var next = position + count * 4;
                for (var i = 0; i < count; i++)
                    targets[i] = next + BinaryPrimitives.ReadInt32LittleEndian(bytes[(position + i * 4)..]);
                position = next;
                operations.Add(new(offset, instruction, 0, targets));
                continue;
            }
            var size = (info >> 1) & 0xf;
            Require(bytes, position, size);
            var isBranch = (info & BranchFlag) != 0;
            var operand = size switch
            {
                1 => isBranch || code == 0x1f ? (sbyte)bytes[position] : bytes[position],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(bytes[position..]),
                4 or 8 => BinaryPrimitives.ReadInt32LittleEndian(bytes[position..]),
                _ => 0
            };
            position += size;
            operations.Add(new(offset, instruction, isBranch ? position + operand : operand, null));
        }
        return operations;
    }

    private static ushort ReadOp(ReadOnlySpan<byte> bytes, ref int position, int offset, out int code)
    {
        var b = bytes[position++];
        ushort info;
        if (b == 0xfe)
        {
            Require(bytes, position, 1);
            var b2 = bytes[position++];
            code = 0xfe00 | b2;
            info = TwoByteTable[b2];
        }
        else
        {
            code = b;
            info = SingleByteTable[b];
        }
        if ((info & ValidFlag) == 0)
            throw new BadImageFormatException($"Unknown IL opcode at IL_{offset:x4}.");
        return info;
    }

    private static void SkipSwitch(ReadOnlySpan<byte> bytes, ref int position, int offset)
    {
        Require(bytes, position, 4);
        var count = BinaryPrimitives.ReadInt32LittleEndian(bytes[position..]);
        position += 4;
        if (count < 0 || count > (bytes.Length - position) / 4)
            throw new BadImageFormatException($"Invalid switch operand at IL_{offset:x4}.");
        position += count * 4;
    }

    // br.s to blt.un.s, br to blt.un, leave and leave.s.
    private static bool IsBranch(int code) => code is >= 0x2b and <= 0x44 or 0xdd or 0xde;

    private static IlOperandKind ClassifyOperand(int code) => code switch
    {
        0x27 or 0x28 or 0x6f or 0x73 or 0xfe06 or 0xfe07 => IlOperandKind.Method,
        >= 0x7b and <= 0x80 => IlOperandKind.Field,
        0x70 or 0x71 or 0x74 or 0x75 or 0x79 or 0x81 or 0x8c or 0x8d or 0x8f
            or 0xa3 or 0xa4 or 0xa5 or 0xc2 or 0xc6 or 0xfe15 or 0xfe16 or 0xfe1c => IlOperandKind.Type,
        0xd0 => IlOperandKind.Token,
        0x72 => IlOperandKind.String,
        0xfe0f or 0xfe17 or 0xfe18 => IlOperandKind.Unsafe,
        _ => IlOperandKind.None
    };

    private static int OperandSize(int code) => code switch
    {
        >= 0x0e and <= 0x13 or 0x1f or >= 0x2b and <= 0x37 or 0xde or 0xfe12 or 0xfe19 => 1,
        >= 0xfe09 and <= 0xfe0e => 2,
        0x21 or 0x23 => 8,
        0x20 or 0x22 or 0x27 or 0x28 or 0x29 or >= 0x38 and <= 0x44
            or 0x6f or 0x70 or 0x71 or 0x72 or 0x73 or 0x74 or 0x75 or 0x79
            or >= 0x7b and <= 0x81 or 0x8c or 0x8d or 0x8f
            or 0xa3 or 0xa4 or 0xa5 or 0xc2 or 0xc6 or 0xd0 or 0xdd
            or 0xfe06 or 0xfe07 or 0xfe15 or 0xfe16 or 0xfe1c => 4,
        _ => 0
    };

    private static void Require(ReadOnlySpan<byte> bytes, int start, int count)
    {
        if (start < 0 || count < 0 || count > bytes.Length - start)
            throw new BadImageFormatException("Truncated IL operand.");
    }
}
