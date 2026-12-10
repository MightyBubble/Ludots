using System.Runtime.InteropServices;

namespace Ludots.TslMaterial;

public enum TslResult : int
{
    Ok = 0,
    InvalidArgument = 1,
    InvalidContext = 2,
    InvalidHandle = 3,
    TruncatedHeader = 10,
    BadMagic = 11,
    UnsupportedVersion = 12,
    InvalidFlags = 13,
    UnknownShell = 14,
    InstructionLimit = 15,
    ConstantLimit = 16,
    InvalidTextureMask = 17,
    SizeMismatch = 18,
    CrcMismatch = 19,
    UnknownOpcode = 20,
    RegisterOutOfRange = 21,
    ConstantOutOfRange = 22,
    InstanceSlotOutOfRange = 23,
    TextureSlotUndeclared = 24,
    InvalidChannel = 25,
    MissingBaseColorOutput = 26,
    ShellMismatch = 27,
    NotFound = 28,
}

public enum TslShellKind : uint
{
    StaticOpaque = 1u,
    StaticMasked = 2u,
    StaticTranslucent = 3u,
    CrowdOpaque = 4u,
    CrowdMasked = 5u,
    StaticOpaqueTwoSided = 6u,
}

[Flags]
public enum TslProgramFlags : uint
{
    None = 0u,
    UsesWpo = 1u << 0,
    UsesOpacityMask = 1u << 1,
    UsesTime = 1u << 2,
    UsesWorldPos = 1u << 3,
    AllValidMask = UsesWpo | UsesOpacityMask | UsesTime | UsesWorldPos,
}

public enum TslOpcode : byte
{
    LoadConst = 1,
    LoadUv = 2,
    LoadWorldPos = 3,
    LoadTime = 4,
    LoadInstanceSlot = 5,
    SampleTex = 6,
    UvTransform = 7,
    Add = 8,
    Sub = 9,
    Mul = 10,
    Mad = 11,
    Lerp = 12,
    Clamp = 13,
    Smoothstep = 14,
    Fresnel = 15,
    SinCos = 16,
    OutBaseColor = 17,
    OutNormal = 18,
    OutOrm = 19,
    OutEmissive = 20,
    OutOpacityWpo = 21,
    SplatChannel = 22,
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct TslBytecodeHeader(
    uint Magic,
    uint Version,
    uint Flags,
    uint ShellKind,
    uint InstructionCount,
    uint ConstantCount,
    uint TextureSlotMask,
    uint PayloadCrc32);

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct TslInstructionWord(
    uint Word0,
    uint Word1,
    uint Imm0Bits,
    uint Imm1Bits)
{
    public TslOpcode Opcode => (TslOpcode)(Word0 & 0xFFu);
    public byte Dst => (byte)((Word0 >> 8) & 0xFFu);
    public byte SrcA => (byte)((Word0 >> 16) & 0xFFu);
    public byte SrcB => (byte)((Word0 >> 24) & 0xFFu);
    public byte SrcC => (byte)(Word1 & 0xFFu);
    public byte Aux0 => (byte)((Word1 >> 8) & 0xFFu);
    public byte Aux1 => (byte)((Word1 >> 16) & 0xFFu);
    public float Imm0 => BitConverter.UInt32BitsToSingle(Imm0Bits);
    public float Imm1 => BitConverter.UInt32BitsToSingle(Imm1Bits);
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct TslConstantVec4(float X, float Y, float Z, float W);

public sealed record TslParsedProgram(
    TslBytecodeHeader Header,
    TslInstructionWord[] Instructions,
    TslConstantVec4[] Constants);

public static class TslBytecodeProtocol
{
    public const uint Magic = 0x43425354u; // "TSBC"
    public const uint Version = 1u;
    public const int HeaderBytes = 32;
    public const int InstructionBytes = 16;
    public const int ConstantBytes = 16;

    public const int MaxInstructions = 64;
    public const int MaxRegisters = 16;
    public const int MaxConstants = 32;
    public const int MaxTextureSlots = 6;
    public const int MaxInstanceSlots = 16;

    public const ulong ExpectedAbiFingerprint = 0xE3C8B85755C9FE2DUL;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
            {
                c = (c & 1u) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            }
            table[i] = c;
        }
        return table;
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc = Crc32Table[(crc ^ b) & 0xFFu] ^ (crc >> 8);
        }
        return crc ^ 0xFFFFFFFFu;
    }

    public static ulong ComputeAbiFingerprint()
    {
        ReadOnlySpan<uint> words =
        [
            Magic,
            Version,
            (uint)HeaderBytes,
            (uint)InstructionBytes,
            (uint)ConstantBytes,
            (uint)MaxInstructions,
            (uint)MaxRegisters,
            (uint)MaxConstants,
            (uint)MaxTextureSlots,
            (uint)MaxInstanceSlots,
            (uint)TslShellKind.StaticOpaque,
            (uint)TslShellKind.StaticMasked,
            (uint)TslShellKind.StaticTranslucent,
            (uint)TslShellKind.CrowdOpaque,
            (uint)TslShellKind.CrowdMasked,
            (uint)TslShellKind.StaticOpaqueTwoSided,
            (uint)TslProgramFlags.AllValidMask,
            (uint)TslOpcode.LoadConst,
            (uint)TslOpcode.LoadUv,
            (uint)TslOpcode.LoadWorldPos,
            (uint)TslOpcode.LoadTime,
            (uint)TslOpcode.LoadInstanceSlot,
            (uint)TslOpcode.SampleTex,
            (uint)TslOpcode.UvTransform,
            (uint)TslOpcode.Add,
            (uint)TslOpcode.Sub,
            (uint)TslOpcode.Mul,
            (uint)TslOpcode.Mad,
            (uint)TslOpcode.Lerp,
            (uint)TslOpcode.Clamp,
            (uint)TslOpcode.Smoothstep,
            (uint)TslOpcode.Fresnel,
            (uint)TslOpcode.SinCos,
            (uint)TslOpcode.OutBaseColor,
            (uint)TslOpcode.OutNormal,
            (uint)TslOpcode.OutOrm,
            (uint)TslOpcode.OutEmissive,
            (uint)TslOpcode.OutOpacityWpo,
            (uint)TslOpcode.SplatChannel,
            0x54534C31u,
        ];

        ulong hash = 14695981039346656037UL;
        foreach (uint word in words)
        {
            for (int shift = 0; shift < 32; shift += 8)
            {
                hash = unchecked((hash ^ ((word >> shift) & 0xFFu)) * 1099511628211UL);
            }
        }
        return hash;
    }

    public static bool TryParseShellName(string name, out TslShellKind kind)
    {
        switch (name)
        {
            case "shell.static.opaque":
                kind = TslShellKind.StaticOpaque;
                return true;
            case "shell.static.masked":
                kind = TslShellKind.StaticMasked;
                return true;
            case "shell.static.translucent":
                kind = TslShellKind.StaticTranslucent;
                return true;
            case "shell.crowd.opaque":
                kind = TslShellKind.CrowdOpaque;
                return true;
            case "shell.crowd.masked":
                kind = TslShellKind.CrowdMasked;
                return true;
            case "shell.static.opaque.twosided":
                kind = TslShellKind.StaticOpaqueTwoSided;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    public static string ToShellName(TslShellKind kind) => kind switch
    {
        TslShellKind.StaticOpaque => "shell.static.opaque",
        TslShellKind.StaticMasked => "shell.static.masked",
        TslShellKind.StaticTranslucent => "shell.static.translucent",
        TslShellKind.CrowdOpaque => "shell.crowd.opaque",
        TslShellKind.CrowdMasked => "shell.crowd.masked",
        TslShellKind.StaticOpaqueTwoSided => "shell.static.opaque.twosided",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown shell kind"),
    };

    public static bool IsValidShellKind(uint value) => value is >= 1u and <= 6u;
}
