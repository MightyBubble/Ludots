using System.Text.Json;

namespace Ludots.TslMaterial;

public sealed record TslTextureSlotDescriptor(
    int SlotIndex,
    string RelativePath,
    string ColorSpace,
    uint VkFormat);

public sealed record TslMaterialManifest(
    int SchemaVersion,
    string MaterialId,
    string Mode,
    TslShellKind ShellKind,
    string? BytecodeRelativePath,
    IReadOnlyList<TslTextureSlotDescriptor> Textures);

public static class TslMaterialManifestLoader
{
    public static TslMaterialManifest LoadAndValidate(string materialDirectory)
    {
        if (string.IsNullOrWhiteSpace(materialDirectory) || !Directory.Exists(materialDirectory))
            throw new DirectoryNotFoundException($"Material directory not found: {materialDirectory}");

        string manifestPath = Path.Combine(materialDirectory, "material.json");
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException($"Missing material.json in {materialDirectory}", manifestPath);

        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var root = doc.RootElement;

        int schemaVersion = root.TryGetProperty("schemaVersion", out var sv) ? sv.GetInt32() : 0;
        if (schemaVersion != 1)
            throw new InvalidDataException($"Unsupported material.json schemaVersion={schemaVersion}.");

        string materialId = root.GetProperty("materialId").GetString()
            ?? throw new InvalidDataException("Missing materialId.");
        string mode = root.GetProperty("mode").GetString()
            ?? throw new InvalidDataException("Missing mode.");
        if (mode is not ("standard" or "bytecode"))
            throw new InvalidDataException($"Unsupported material mode '{mode}'.");

        string shellName = root.GetProperty("shell").GetString()
            ?? throw new InvalidDataException("Missing shell.");
        if (!TslBytecodeProtocol.TryParseShellName(shellName, out var shellKind))
            throw new InvalidDataException($"Unknown mother shell '{shellName}'.");

        string? bytecodePath = null;
        if (mode == "bytecode")
        {
            if (!root.TryGetProperty("bytecode", out var bc) || bc.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(bc.GetString()))
                throw new InvalidDataException($"Missing required 'bytecode' path for bytecode material '{materialId}'.");
            bytecodePath = bc.GetString();
            ValidateSafeRelativePath(bytecodePath!, "bytecode");
            string fullBc = Path.Combine(materialDirectory, bytecodePath!);
            if (!File.Exists(fullBc))
                throw new FileNotFoundException($"Missing bytecode file '{bytecodePath}' for bytecode material '{materialId}'.", fullBc);
        }

        var textures = new List<TslTextureSlotDescriptor>();
        if (root.TryGetProperty("textures", out var texObj) && texObj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in texObj.EnumerateObject())
            {
                if (!prop.Name.StartsWith("slot", StringComparison.Ordinal)
                    || !int.TryParse(prop.Name.AsSpan(4), out int slotIdx)
                    || slotIdx < 0
                    || slotIdx >= TslBytecodeProtocol.MaxTextureSlots)
                {
                    throw new InvalidDataException($"Invalid texture slot key '{prop.Name}'.");
                }

                string relFile = prop.Value.GetProperty("file").GetString()
                    ?? throw new InvalidDataException($"Missing file path on {prop.Name}.");
                ValidateSafeRelativePath(relFile, prop.Name);
                string colorSpace = prop.Value.TryGetProperty("colorSpace", out var cs) ? cs.GetString() ?? "linear" : "linear";
                uint vkFormat = prop.Value.TryGetProperty("vkFormat", out var vf) ? vf.GetUInt32() : 0u;

                string fullTex = Path.Combine(materialDirectory, relFile);
                if (!File.Exists(fullTex))
                    throw new FileNotFoundException($"Missing texture file '{relFile}' for slot {slotIdx}.", fullTex);

                byte[] ktxBytes = File.ReadAllBytes(fullTex);
                if (!Ktx2BcnInspector.TryInspect(ktxBytes, out var ktxInfo, out string err))
                    throw new InvalidDataException($"Invalid KTX2 texture '{relFile}': {err}");
                if (vkFormat != 0u && ktxInfo.VkFormat != vkFormat)
                    throw new InvalidDataException($"Texture '{relFile}' vkFormat mismatch: manifest={vkFormat}, file={ktxInfo.VkFormat}.");

                textures.Add(new TslTextureSlotDescriptor(slotIdx, relFile, colorSpace, ktxInfo.VkFormat));
            }
        }

        return new TslMaterialManifest(schemaVersion, materialId, mode, shellKind, bytecodePath, textures);
    }

    private static void ValidateSafeRelativePath(string relPath, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(relPath)
            || Path.IsPathRooted(relPath)
            || relPath.Contains("..", StringComparison.Ordinal)
            || relPath.Contains(':', StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Unsafe relative path '{relPath}' in field '{fieldName}'.");
        }
    }
}
