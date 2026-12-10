using System.Buffers.Binary;

namespace Ludots.TslMaterial;

public readonly record struct Ktx2HeaderInfo(
    uint VkFormat,
    uint PixelWidth,
    uint PixelHeight,
    uint LevelCount,
    bool IsSrgb);

public static class Ktx2BcnInspector
{
    private static readonly byte[] Ktx2Magic =
    [
        0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A,
    ];

    private static bool IsSupportedBcnFormat(uint vkFormat, out bool isSrgb)
    {
        switch (vkFormat)
        {
            case 131:
            case 139:
            case 141:
            case 145:
                isSrgb = false;
                return true;
            case 132:
            case 146:
                isSrgb = true;
                return true;
            default:
                isSrgb = false;
                return false;
        }
    }

    public static bool TryInspect(ReadOnlySpan<byte> data, out Ktx2HeaderInfo info, out string error)
    {
        info = default;
        if (data.Length < 80)
        {
            error = "KTX2 file truncated (< 80 bytes header).";
            return false;
        }
        if (!data.Slice(0, 12).SequenceEqual(Ktx2Magic))
        {
            error = "Invalid KTX2 magic signature.";
            return false;
        }

        uint vkFormat = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4));
        uint width = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(20, 4));
        uint height = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(24, 4));
        uint levelCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(40, 4));

        if (!IsSupportedBcnFormat(vkFormat, out bool isSrgb))
        {
            error = $"Unsupported or uncompressed KTX2 vkFormat={vkFormat}; only BC1/BC4/BC5/BC7 are permitted.";
            return false;
        }
        if (width == 0 || height == 0)
        {
            error = $"Invalid KTX2 dimensions {width}x{height}.";
            return false;
        }
        if (levelCount == 0 || levelCount > 16)
        {
            error = $"Invalid KTX2 mip levelCount={levelCount}.";
            return false;
        }

        long levelTableEnd = 80L + levelCount * 24L;
        if (data.Length < levelTableEnd)
        {
            error = "KTX2 file truncated before end of level index table.";
            return false;
        }

        for (uint lvl = 0; lvl < levelCount; lvl++)
        {
            int entryOff = 80 + (int)(lvl * 24);
            ulong byteOffset = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(entryOff, 8));
            ulong byteLength = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(entryOff + 8, 8));
            if (byteLength == 0 || byteOffset < (ulong)levelTableEnd || byteOffset > (ulong)data.Length || byteLength > (ulong)data.Length - byteOffset)
            {
                error = $"KTX2 mip level {lvl} range [{byteOffset}..+{byteLength}] is out of bounds (file={data.Length}).";
                return false;
            }
        }

        info = new Ktx2HeaderInfo(vkFormat, width, height, levelCount, isSrgb);
        error = string.Empty;
        return true;
    }
}
