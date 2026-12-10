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

    // Supported GPU block-compressed formats: BC1 (131/132), BC4 (139), BC5 (141), BC7 (145/146)
    private static bool IsSupportedBcnFormat(uint vkFormat, out bool isSrgb)
    {
        switch (vkFormat)
        {
            case 131: // VK_FORMAT_BC1_RGB_UNORM_BLOCK
            case 139: // VK_FORMAT_BC4_UNORM_BLOCK
            case 141: // VK_FORMAT_BC5_UNORM_BLOCK
            case 145: // VK_FORMAT_BC7_UNORM_BLOCK
                isSrgb = false;
                return true;
            case 132: // VK_FORMAT_BC1_RGB_SRGB_BLOCK
            case 146: // VK_FORMAT_BC7_SRGB_BLOCK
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

        if (levelCount == 0)
        {
            error = "KTX2 texture must carry at least one mip level.";
            return false;
        }

        info = new Ktx2HeaderInfo(vkFormat, width, height, levelCount, isSrgb);
        error = string.Empty;
        return true;
    }
}
