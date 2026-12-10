using System.Buffers.Binary;

namespace Ludots.TslMaterial;

public readonly record struct TslValidationReport(
    TslResult Result,
    int ErrorInstructionIndex,
    TslParsedProgram? Program)
{
    public bool IsOk => Result == TslResult.Ok && Program is not null;
}

public static class TslBytecodeValidator
{
    private static bool IsFloatImmediateOpcode(TslOpcode op) => op is
        TslOpcode.Clamp or TslOpcode.Fresnel or TslOpcode.SinCos or
        TslOpcode.OutNormal or TslOpcode.OutOrm or TslOpcode.OutOpacityWpo;

    public static TslValidationReport ValidateAndParse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < TslBytecodeProtocol.HeaderBytes)
            return new(TslResult.TruncatedHeader, -1, null);

        var header = new TslBytecodeHeader(
            Magic: BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0, 4)),
            Version: BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(4, 4)),
            Flags: BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8, 4)),
            ShellKind: BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4)),
            InstructionCount: BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(16, 4)),
            ConstantCount: BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(20, 4)),
            TextureSlotMask: BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(24, 4)),
            PayloadCrc32: BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(28, 4)));

        if (header.Magic != TslBytecodeProtocol.Magic) return new(TslResult.BadMagic, -1, null);
        if (header.Version != TslBytecodeProtocol.Version) return new(TslResult.UnsupportedVersion, -1, null);
        if ((header.Flags & ~(uint)TslProgramFlags.AllValidMask) != 0u) return new(TslResult.InvalidFlags, -1, null);
        if (!TslBytecodeProtocol.IsValidShellKind(header.ShellKind)) return new(TslResult.UnknownShell, -1, null);
        if (header.InstructionCount == 0u || header.InstructionCount > TslBytecodeProtocol.MaxInstructions)
            return new(TslResult.InstructionLimit, -1, null);
        if (header.ConstantCount > TslBytecodeProtocol.MaxConstants)
            return new(TslResult.ConstantLimit, -1, null);

        uint validTexMask = (1u << TslBytecodeProtocol.MaxTextureSlots) - 1u;
        if ((header.TextureSlotMask & ~validTexMask) != 0u)
            return new(TslResult.InvalidTextureMask, -1, null);

        long expectedBytes = TslBytecodeProtocol.HeaderBytes
            + header.InstructionCount * (long)TslBytecodeProtocol.InstructionBytes
            + header.ConstantCount * (long)TslBytecodeProtocol.ConstantBytes;
        if (bytes.Length != expectedBytes)
            return new(TslResult.SizeMismatch, -1, null);

        uint actualCrc = TslBytecodeProtocol.ComputeCrc32(bytes.Slice(TslBytecodeProtocol.HeaderBytes));
        if (actualCrc != header.PayloadCrc32)
            return new(TslResult.CrcMismatch, -1, null);

        var instructions = new TslInstructionWord[header.InstructionCount];
        bool hasBaseColorOutput = false;
        int offset = TslBytecodeProtocol.HeaderBytes;

        for (int i = 0; i < instructions.Length; i++)
        {
            uint w0 = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4));
            uint w1 = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset + 4, 4));
            uint imm0 = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset + 8, 4));
            uint imm1 = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset + 12, 4));
            offset += TslBytecodeProtocol.InstructionBytes;

            var inst = new TslInstructionWord(w0, w1, imm0, imm1);
            byte rawOp = (byte)(w0 & 0xFFu);
            byte swizzle = (byte)((w1 >> 24) & 0xFFu);
            if (rawOp < (byte)TslOpcode.LoadConst || rawOp > (byte)TslOpcode.SplatChannel)
                return new(TslResult.UnknownOpcode, i, null);
            if (swizzle != 0)
                return new(TslResult.InvalidArgument, i, null);

            if (inst.Dst >= TslBytecodeProtocol.MaxRegisters
                || inst.SrcA >= TslBytecodeProtocol.MaxRegisters
                || inst.SrcB >= TslBytecodeProtocol.MaxRegisters
                || inst.SrcC >= TslBytecodeProtocol.MaxRegisters)
            {
                return new(TslResult.RegisterOutOfRange, i, null);
            }

            if (IsFloatImmediateOpcode(inst.Opcode))
            {
                if (!float.IsFinite(inst.Imm0) || !float.IsFinite(inst.Imm1))
                    return new(TslResult.InvalidArgument, i, null);
                if (inst.Opcode == TslOpcode.Clamp && inst.Imm0 > inst.Imm1)
                    return new(TslResult.InvalidArgument, i, null);
            }

            switch (inst.Opcode)
            {
                case TslOpcode.LoadConst:
                    if (inst.Aux0 >= header.ConstantCount) return new(TslResult.ConstantOutOfRange, i, null);
                    break;
                case TslOpcode.LoadInstanceSlot:
                {
                    int width = inst.Aux1 == 0 ? 1 : inst.Aux1;
                    if (width > 4 || inst.Aux0 + width > TslBytecodeProtocol.MaxInstanceSlots)
                        return new(TslResult.InstanceSlotOutOfRange, i, null);
                    break;
                }
                case TslOpcode.SampleTex:
                    if (inst.Aux0 >= TslBytecodeProtocol.MaxTextureSlots
                        || (header.TextureSlotMask & (1u << inst.Aux0)) == 0u)
                    {
                        return new(TslResult.TextureSlotUndeclared, i, null);
                    }
                    break;
                case TslOpcode.Lerp:
                    if (inst.Aux0 > 1) return new(TslResult.InvalidArgument, i, null);
                    break;
                case TslOpcode.SplatChannel:
                    if (inst.Aux0 > 3) return new(TslResult.InvalidChannel, i, null);
                    break;
                case TslOpcode.OutOpacityWpo:
                    if (inst.Aux0 == 0 || inst.Aux0 > 3) return new(TslResult.InvalidArgument, i, null);
                    break;
                case TslOpcode.OutBaseColor:
                    hasBaseColorOutput = true;
                    break;
            }

            instructions[i] = inst;
        }

        if (!hasBaseColorOutput)
            return new(TslResult.MissingBaseColorOutput, -1, null);

        var constants = new TslConstantVec4[header.ConstantCount];
        for (int c = 0; c < constants.Length; c++)
        {
            float x = BitConverter.UInt32BitsToSingle(BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4)));
            float y = BitConverter.UInt32BitsToSingle(BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset + 4, 4)));
            float z = BitConverter.UInt32BitsToSingle(BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset + 8, 4)));
            float w = BitConverter.UInt32BitsToSingle(BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset + 12, 4)));
            offset += TslBytecodeProtocol.ConstantBytes;
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || !float.IsFinite(w))
                return new(TslResult.InvalidArgument, c, null);
            constants[c] = new TslConstantVec4(x, y, z, w);
        }

        return new(TslResult.Ok, -1, new TslParsedProgram(header, instructions, constants));
    }

    public static uint[] PackProgramWordsForGpu(TslParsedProgram program)
    {
        int totalEntries = program.Instructions.Length + program.Constants.Length;
        var words = new uint[totalEntries * 4];
        int dst = 0;
        foreach (var inst in program.Instructions)
        {
            words[dst++] = inst.Word0;
            words[dst++] = inst.Word1;
            words[dst++] = inst.Imm0Bits;
            words[dst++] = inst.Imm1Bits;
        }
        foreach (var c in program.Constants)
        {
            words[dst++] = BitConverter.SingleToUInt32Bits(c.X);
            words[dst++] = BitConverter.SingleToUInt32Bits(c.Y);
            words[dst++] = BitConverter.SingleToUInt32Bits(c.Z);
            words[dst++] = BitConverter.SingleToUInt32Bits(c.W);
        }
        return words;
    }
}
