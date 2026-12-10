using Ludots.TslMaterial.Raylib;

namespace Ludots.TslMaterial.Tests;

internal sealed class FakeTslGpuBufferBackend : ITslGpuBufferBackend
{
    private readonly Dictionary<uint, uint[]> _buffers = new();
    private uint _nextId = 1;

    public int ActiveBufferCount => _buffers.Count;
    public int TotalUploads { get; private set; }
    public int TotalHotUpdates { get; private set; }
    public uint LastBoundBufferId { get; private set; }
    public uint LastBoundSlot { get; private set; }

    public uint CreateSsbo(ReadOnlySpan<uint> words)
    {
        uint id = _nextId++;
        _buffers[id] = words.ToArray();
        TotalUploads++;
        return id;
    }

    public void UpdateSsbo(uint bufferId, ReadOnlySpan<uint> words)
    {
        if (!_buffers.ContainsKey(bufferId))
            throw new InvalidOperationException($"SSBO {bufferId} does not exist.");
        _buffers[bufferId] = words.ToArray();
        TotalHotUpdates++;
    }

    public void BindSsbo(uint bindingPoint, uint bufferId)
    {
        if (!_buffers.ContainsKey(bufferId))
            throw new InvalidOperationException($"SSBO {bufferId} does not exist.");
        LastBoundSlot = bindingPoint;
        LastBoundBufferId = bufferId;
    }

    public void DeleteSsbo(uint bufferId)
    {
        _buffers.Remove(bufferId);
    }
}