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

    public static IlOperandKind ClassifyOperand(int code) => code switch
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

    // What an instruction takes from the stack and leaves there. A call depends on its signature, and a jump, a prefix and
    // what ends a block count as nothing.
    public static (int Pops, int Pushes) StackEffect(ILOpCode code) => code switch
    {
        // Push 1, Pop 0
        ILOpCode.Ldarg_0 or ILOpCode.Ldarg_1 or ILOpCode.Ldarg_2 or ILOpCode.Ldarg_3 or ILOpCode.Ldarg or ILOpCode.Ldarg_s
        or ILOpCode.Ldloc_0 or ILOpCode.Ldloc_1 or ILOpCode.Ldloc_2 or ILOpCode.Ldloc_3 or ILOpCode.Ldloc or ILOpCode.Ldloc_s
        or ILOpCode.Ldstr or ILOpCode.Ldtoken
        or ILOpCode.Ldarga or ILOpCode.Ldarga_s or ILOpCode.Ldloca or ILOpCode.Ldloca_s
        or ILOpCode.Ldnull
        or ILOpCode.Ldc_i4_m1 or ILOpCode.Ldc_i4_0 or ILOpCode.Ldc_i4_1 or ILOpCode.Ldc_i4_2
        or ILOpCode.Ldc_i4_3 or ILOpCode.Ldc_i4_4 or ILOpCode.Ldc_i4_5 or ILOpCode.Ldc_i4_6
        or ILOpCode.Ldc_i4_7 or ILOpCode.Ldc_i4_8 or ILOpCode.Ldc_i4_s or ILOpCode.Ldc_i4
        or ILOpCode.Ldc_i8 or ILOpCode.Ldc_r4 or ILOpCode.Ldc_r8
        or ILOpCode.Ldsfld or ILOpCode.Ldsflda or ILOpCode.Ldftn or ILOpCode.Sizeof or ILOpCode.Arglist => (0, 1),

        // Pop 1, Push 0
        ILOpCode.Pop or ILOpCode.Starg or ILOpCode.Starg_s or ILOpCode.Stsfld or ILOpCode.Initobj
        or ILOpCode.Stloc_0 or ILOpCode.Stloc_1 or ILOpCode.Stloc_2 or ILOpCode.Stloc_3 or ILOpCode.Stloc or ILOpCode.Stloc_s => (1, 0),

        ILOpCode.Dup => (1, 2),

        // Pop 1, Push 1
        ILOpCode.Ldfld or ILOpCode.Ldflda or ILOpCode.Ldlen or ILOpCode.Ldvirtftn
        or ILOpCode.Ldind_i1 or ILOpCode.Ldind_u1 or ILOpCode.Ldind_i2 or ILOpCode.Ldind_u2
        or ILOpCode.Ldind_i4 or ILOpCode.Ldind_u4 or ILOpCode.Ldind_i8 or ILOpCode.Ldind_i
        or ILOpCode.Ldind_r4 or ILOpCode.Ldind_r8 or ILOpCode.Ldind_ref or ILOpCode.Ldobj
        or ILOpCode.Conv_i1 or ILOpCode.Conv_i2 or ILOpCode.Conv_i4 or ILOpCode.Conv_i8
        or ILOpCode.Conv_r4 or ILOpCode.Conv_r8 or ILOpCode.Conv_u4 or ILOpCode.Conv_u8
        or ILOpCode.Conv_r_un or ILOpCode.Conv_i or ILOpCode.Conv_u or ILOpCode.Conv_u2 or ILOpCode.Conv_u1
        or ILOpCode.Conv_ovf_i1 or ILOpCode.Conv_ovf_u1 or ILOpCode.Conv_ovf_i2 or ILOpCode.Conv_ovf_u2
        or ILOpCode.Conv_ovf_i4 or ILOpCode.Conv_ovf_u4 or ILOpCode.Conv_ovf_i8 or ILOpCode.Conv_ovf_u8
        or ILOpCode.Conv_ovf_i or ILOpCode.Conv_ovf_u
        or ILOpCode.Conv_ovf_i1_un or ILOpCode.Conv_ovf_i2_un or ILOpCode.Conv_ovf_i4_un or ILOpCode.Conv_ovf_i8_un
        or ILOpCode.Conv_ovf_u1_un or ILOpCode.Conv_ovf_u2_un or ILOpCode.Conv_ovf_u4_un or ILOpCode.Conv_ovf_u8_un
        or ILOpCode.Conv_ovf_i_un or ILOpCode.Conv_ovf_u_un
        or ILOpCode.Neg or ILOpCode.Not or ILOpCode.Box or ILOpCode.Unbox or ILOpCode.Unbox_any
        or ILOpCode.Castclass or ILOpCode.Isinst or ILOpCode.Ckfinite or ILOpCode.Localloc
        or ILOpCode.Mkrefany or ILOpCode.Refanytype or ILOpCode.Refanyval or ILOpCode.Newarr => (1, 1),

        // Pop 2, Push 0
        ILOpCode.Stfld or ILOpCode.Stobj or ILOpCode.Cpobj
        or ILOpCode.Stind_ref or ILOpCode.Stind_i1 or ILOpCode.Stind_i2 or ILOpCode.Stind_i4
        or ILOpCode.Stind_i8 or ILOpCode.Stind_r4 or ILOpCode.Stind_r8 or ILOpCode.Stind_i => (2, 0),

        // Pop 2, Push 1
        ILOpCode.Add or ILOpCode.Add_ovf or ILOpCode.Add_ovf_un
        or ILOpCode.Sub or ILOpCode.Sub_ovf or ILOpCode.Sub_ovf_un
        or ILOpCode.Mul or ILOpCode.Mul_ovf or ILOpCode.Mul_ovf_un
        or ILOpCode.Div or ILOpCode.Div_un or ILOpCode.Rem or ILOpCode.Rem_un
        or ILOpCode.And or ILOpCode.Or or ILOpCode.Xor or ILOpCode.Shl or ILOpCode.Shr or ILOpCode.Shr_un
        or ILOpCode.Ceq or ILOpCode.Cgt or ILOpCode.Cgt_un or ILOpCode.Clt or ILOpCode.Clt_un
        or ILOpCode.Ldelem or ILOpCode.Ldelema
        or ILOpCode.Ldelem_i1 or ILOpCode.Ldelem_u1 or ILOpCode.Ldelem_i2 or ILOpCode.Ldelem_u2
        or ILOpCode.Ldelem_i4 or ILOpCode.Ldelem_u4 or ILOpCode.Ldelem_i8 or ILOpCode.Ldelem_i
        or ILOpCode.Ldelem_r4 or ILOpCode.Ldelem_r8 or ILOpCode.Ldelem_ref => (2, 1),

        // Pop 3, Push 0
        ILOpCode.Stelem or ILOpCode.Stelem_i or ILOpCode.Stelem_i1 or ILOpCode.Stelem_i2
        or ILOpCode.Stelem_i4 or ILOpCode.Stelem_i8 or ILOpCode.Stelem_r4 or ILOpCode.Stelem_r8
        or ILOpCode.Stelem_ref or ILOpCode.Cpblk or ILOpCode.Initblk => (3, 0),

        _ => (0, 0)
    };
}
