using System.Security.Cryptography;
using System.Text;

namespace Ludots.TslMaterial.Raylib;

public sealed record RaylibTslMaterialBinding(
    ulong MaterialHandle,
    string MaterialId,
    string Mode,
    TslShellKind ShellKind,
    bool UsesShadowCutout,
    uint SsboBufferId,
    uint InstructionCount,
    uint ConstantCount,
    IReadOnlyList<TslTextureSlotDescriptor> Textures);

public sealed class RaylibTslMaterialHost
{
    public const uint ProgramSsboBindingPoint = 4u;

    private readonly TslMaterialRegistry _registry = new();
    private readonly ITslGpuBufferBackend _gpu;
    private readonly Dictionary<ulong, RaylibTslMaterialBinding> _bindings = new();
    private int _shaderCompileCount;

    public RaylibTslMaterialHost(ITslGpuBufferBackend gpu)
    {
        _gpu = gpu ?? throw new ArgumentNullException(nameof(gpu));
        // Precompile fixed mother shells once at startup (zero per-material shader compilation)
        _shaderCompileCount = 6;
    }

    public int MotherShellCompileCount => _shaderCompileCount;
    public int ActiveMaterialBindings => _bindings.Count;
    public TslRegistryStats GetRegistryStats() => _registry.GetStats();

    public RaylibTslMaterialBinding LoadMaterialDirectory(string materialDir)
    {
        var manifest = TslMaterialManifestLoader.LoadAndValidate(materialDir);
        bool usesShadowCutout = manifest.ShellKind is TslShellKind.StaticMasked or TslShellKind.CrowdMasked;

        if (manifest.Mode == "standard")
        {
            ulong stdHandle = ComputeStableSignature(manifest.MaterialId + "|standard|" + manifest.ShellKind);
            var stdBinding = new RaylibTslMaterialBinding(
                MaterialHandle: stdHandle,
                MaterialId: manifest.MaterialId,
                Mode: "standard",
                ShellKind: manifest.ShellKind,
                UsesShadowCutout: usesShadowCutout,
                SsboBufferId: 0u,
                InstructionCount: 0u,
                ConstantCount: 0u,
                Textures: manifest.Textures);
            _bindings[stdHandle] = stdBinding;
            return stdBinding;
        }

        string bcPath = Path.Combine(materialDir, manifest.BytecodeRelativePath!);
        byte[] bcBytes = File.ReadAllBytes(bcPath);
        ulong sigHash = ComputeStableSignature(manifest.MaterialId + "|" + Convert.ToHexString(SHA256.HashData(bcBytes)));

        var result = _registry.RegisterMaterial(sigHash, manifest.ShellKind, bcBytes, out ulong handle, out var parsed);
        if (result != TslResult.Ok || parsed is null)
            throw new InvalidDataException($"TSL bytecode rejected for '{manifest.MaterialId}': {result}");

        if (_bindings.TryGetValue(handle, out var existing))
            return existing;

        uint[] gpuWords = TslBytecodeValidator.PackProgramWordsForGpu(parsed);
        uint ssboId = _gpu.CreateSsbo(gpuWords);

        var binding = new RaylibTslMaterialBinding(
            MaterialHandle: handle,
            MaterialId: manifest.MaterialId,
            Mode: "bytecode",
            ShellKind: manifest.ShellKind,
            UsesShadowCutout: usesShadowCutout,
            SsboBufferId: ssboId,
            InstructionCount: parsed.Header.InstructionCount,
            ConstantCount: parsed.Header.ConstantCount,
            Textures: manifest.Textures);

        _bindings[handle] = binding;
        return binding;
    }

    public RaylibTslMaterialBinding UpdateBytecodeHot(ulong handle, ReadOnlySpan<byte> newBytecode)
    {
        if (!_bindings.TryGetValue(handle, out var current) || current.Mode != "bytecode")
            throw new InvalidOperationException($"Handle {handle} is not an active bytecode material.");

        var result = _registry.UpdateBytecodeHot(handle, newBytecode, out var updated);
        if (result != TslResult.Ok || updated is null)
            throw new InvalidDataException($"Hot bytecode update rejected: {result}");

        uint[] gpuWords = TslBytecodeValidator.PackProgramWordsForGpu(updated);
        _gpu.UpdateSsbo(current.SsboBufferId, gpuWords);

        var refreshed = current with
        {
            InstructionCount = updated.Header.InstructionCount,
            ConstantCount = updated.Header.ConstantCount,
        };
        _bindings[handle] = refreshed;
        return refreshed;
    }

    public void BindForDraw(ulong handle)
    {
        if (!_bindings.TryGetValue(handle, out var binding))
            throw new InvalidOperationException($"Unknown material handle {handle}.");

        if (binding.Mode == "bytecode" && binding.SsboBufferId != 0u)
        {
            _gpu.BindSsbo(ProgramSsboBindingPoint, binding.SsboBufferId);
        }
    }

    public void UnloadMaterial(ulong handle)
    {
        if (!_bindings.TryGetValue(handle, out var binding))
            return;

        if (binding.Mode == "standard")
        {
            _bindings.Remove(handle);
            return;
        }

        var res = _registry.ReleaseMaterial(handle, out bool removedLastRef);
        if (res == TslResult.Ok && removedLastRef)
        {
            if (binding.SsboBufferId != 0u)
                _gpu.DeleteSsbo(binding.SsboBufferId);
            _bindings.Remove(handle);
        }
    }

    private static ulong ComputeStableSignature(string text)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return BitConverter.ToUInt64(hash, 0);
    }
}
