using System.Runtime.InteropServices;

namespace Ludots.TslMaterial.Raylib;

public interface ITslGpuBufferBackend
{
    uint CreateSsbo(ReadOnlySpan<uint> words);
    void UpdateSsbo(uint bufferId, ReadOnlySpan<uint> words);
    void BindSsbo(uint bindingPoint, uint bufferId);
    void DeleteSsbo(uint bufferId);
    int ActiveBufferCount { get; }
}

/// <summary>
/// OpenGL 4.30 SSBO backend for the Raylib TSL material plugin.
/// Resolves GL 4.3 buffer entry points from the active OpenGL context without coupling to core Raylib renderers.
/// </summary>
public sealed class OpenGl43TslGpuBufferBackend : ITslGpuBufferBackend
{
    private const uint GlShaderStorageBuffer = 0x90D2u;
    private const uint GlDynamicDraw = 0x88E8u;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private unsafe delegate void GlGenBuffersFn(int n, uint* buffers);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlBindBufferFn(uint target, uint buffer);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private unsafe delegate void GlBufferDataFn(uint target, nint size, void* data, uint usage);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlBindBufferBaseFn(uint target, uint index, uint buffer);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private unsafe delegate void GlDeleteBuffersFn(int n, uint* buffers);

    private readonly GlGenBuffersFn _genBuffers;
    private readonly GlBindBufferFn _bindBuffer;
    private readonly GlBufferDataFn _bufferData;
    private readonly GlBindBufferBaseFn _bindBufferBase;
    private readonly GlDeleteBuffersFn _deleteBuffers;
    private readonly HashSet<uint> _liveBuffers = new();

    public OpenGl43TslGpuBufferBackend(Func<string, IntPtr> procAddressResolver)
    {
        ArgumentNullException.ThrowIfNull(procAddressResolver);
        _genBuffers = Resolve<GlGenBuffersFn>(procAddressResolver, "glGenBuffers");
        _bindBuffer = Resolve<GlBindBufferFn>(procAddressResolver, "glBindBuffer");
        _bufferData = Resolve<GlBufferDataFn>(procAddressResolver, "glBufferData");
        _bindBufferBase = Resolve<GlBindBufferBaseFn>(procAddressResolver, "glBindBufferBase");
        _deleteBuffers = Resolve<GlDeleteBuffersFn>(procAddressResolver, "glDeleteBuffers");
    }

    public int ActiveBufferCount => _liveBuffers.Count;

    public unsafe uint CreateSsbo(ReadOnlySpan<uint> words)
    {
        uint id = 0;
        _genBuffers(1, &id);
        if (id == 0)
            throw new InvalidOperationException("OpenGL glGenBuffers returned 0 for TSL SSBO.");

        _bindBuffer(GlShaderStorageBuffer, id);
        fixed (uint* ptr = words)
        {
            _bufferData(GlShaderStorageBuffer, (nint)(words.Length * sizeof(uint)), ptr, GlDynamicDraw);
        }
        _bindBuffer(GlShaderStorageBuffer, 0);
        _liveBuffers.Add(id);
        return id;
    }

    public unsafe void UpdateSsbo(uint bufferId, ReadOnlySpan<uint> words)
    {
        if (!_liveBuffers.Contains(bufferId))
            throw new InvalidOperationException($"TSL SSBO {bufferId} is not tracked by this backend.");

        _bindBuffer(GlShaderStorageBuffer, bufferId);
        fixed (uint* ptr = words)
        {
            _bufferData(GlShaderStorageBuffer, (nint)(words.Length * sizeof(uint)), ptr, GlDynamicDraw);
        }
        _bindBuffer(GlShaderStorageBuffer, 0);
    }

    public void BindSsbo(uint bindingPoint, uint bufferId)
    {
        if (!_liveBuffers.Contains(bufferId))
            throw new InvalidOperationException($"TSL SSBO {bufferId} is not tracked by this backend.");
        _bindBufferBase(GlShaderStorageBuffer, bindingPoint, bufferId);
    }

    public unsafe void DeleteSsbo(uint bufferId)
    {
        if (!_liveBuffers.Remove(bufferId))
            return;
        uint id = bufferId;
        _deleteBuffers(1, &id);
    }

    private static T Resolve<T>(Func<string, IntPtr> resolver, string name) where T : Delegate
    {
        IntPtr fn = resolver(name);
        if (fn == IntPtr.Zero)
            throw new InvalidOperationException($"Required OpenGL 4.30 function '{name}' is unavailable on the active context.");
        return Marshal.GetDelegateForFunctionPointer<T>(fn);
    }
}