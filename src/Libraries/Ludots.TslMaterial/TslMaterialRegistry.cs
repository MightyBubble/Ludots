namespace Ludots.TslMaterial;

public readonly record struct TslRegistryStats(
    int ActiveMaterialCount,
    int UniqueBytecodeCount,
    int TotalRegistrations,
    int TotalHotUpdates,
    int TotalRejections);

public sealed class TslMaterialRegistry
{
    private sealed class Entry
    {
        public ulong Handle { get; init; }
        public ulong SignatureHash { get; set; }
        public TslShellKind ShellKind { get; init; }
        public TslParsedProgram Program { get; set; } = null!;
        public uint BytecodeCrc32 { get; set; }
        public int RefCount { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<ulong, Entry> _byHandle = new();
    private readonly Dictionary<ulong, ulong> _signatureToHandle = new();
    private ulong _nextHandle = 1;
    private int _totalRegistrations;
    private int _totalHotUpdates;
    private int _totalRejections;

    public TslResult RegisterMaterial(
        ulong signatureHash,
        TslShellKind expectedShell,
        ReadOnlySpan<byte> bytecode,
        out ulong handle,
        out TslParsedProgram? parsedProgram)
    {
        handle = 0;
        parsedProgram = null;

        if (!TslBytecodeProtocol.IsValidShellKind((uint)expectedShell))
        {
            lock (_gate) { _totalRejections++; }
            return TslResult.UnknownShell;
        }

        var report = TslBytecodeValidator.ValidateAndParse(bytecode);
        if (!report.IsOk)
        {
            lock (_gate) { _totalRejections++; }
            return report.Result;
        }

        if (report.Program!.Header.ShellKind != (uint)expectedShell)
        {
            lock (_gate) { _totalRejections++; }
            return TslResult.ShellMismatch;
        }

        lock (_gate)
        {
            if (signatureHash != 0 && _signatureToHandle.TryGetValue(signatureHash, out ulong existingHandle))
            {
                var existing = _byHandle[existingHandle];
                if (existing.ShellKind != expectedShell)
                {
                    _totalRejections++;
                    return TslResult.ShellMismatch;
                }
                existing.RefCount++;
                _totalRegistrations++;
                handle = existingHandle;
                parsedProgram = existing.Program;
                return TslResult.Ok;
            }

            ulong newHandle = _nextHandle++;
            var entry = new Entry
            {
                Handle = newHandle,
                SignatureHash = signatureHash,
                ShellKind = expectedShell,
                Program = report.Program!,
                BytecodeCrc32 = report.Program!.Header.PayloadCrc32,
                RefCount = 1,
            };
            _byHandle[newHandle] = entry;
            if (signatureHash != 0)
                _signatureToHandle[signatureHash] = newHandle;

            _totalRegistrations++;
            handle = newHandle;
            parsedProgram = entry.Program;
            return TslResult.Ok;
        }
    }

    public TslResult UpdateBytecodeHot(
        ulong handle,
        ReadOnlySpan<byte> bytecode,
        out TslParsedProgram? updatedProgram)
    {
        updatedProgram = null;
        var report = TslBytecodeValidator.ValidateAndParse(bytecode);
        if (!report.IsOk)
        {
            lock (_gate) { _totalRejections++; }
            return report.Result;
        }

        lock (_gate)
        {
            if (!_byHandle.TryGetValue(handle, out var entry))
                return TslResult.InvalidHandle;
            if (report.Program!.Header.ShellKind != (uint)entry.ShellKind)
            {
                _totalRejections++;
                return TslResult.ShellMismatch;
            }

            if (entry.SignatureHash != 0)
            {
                _signatureToHandle.Remove(entry.SignatureHash);
                entry.SignatureHash = 0;
            }
            entry.Program = report.Program!;
            entry.BytecodeCrc32 = report.Program!.Header.PayloadCrc32;
            _totalHotUpdates++;
            updatedProgram = entry.Program;
            return TslResult.Ok;
        }
    }

    public TslResult ReleaseMaterial(ulong handle, out bool removedLastRef)
    {
        removedLastRef = false;
        lock (_gate)
        {
            if (!_byHandle.TryGetValue(handle, out var entry))
                return TslResult.InvalidHandle;

            entry.RefCount--;
            if (entry.RefCount <= 0)
            {
                if (entry.SignatureHash != 0)
                    _signatureToHandle.Remove(entry.SignatureHash);
                _byHandle.Remove(handle);
                removedLastRef = true;
            }
            return TslResult.Ok;
        }
    }

    public TslRegistryStats GetStats()
    {
        lock (_gate)
        {
            var uniqueCrcs = new HashSet<uint>();
            foreach (var entry in _byHandle.Values)
                uniqueCrcs.Add(entry.BytecodeCrc32);

            return new TslRegistryStats(
                ActiveMaterialCount: _byHandle.Count,
                UniqueBytecodeCount: uniqueCrcs.Count,
                TotalRegistrations: _totalRegistrations,
                TotalHotUpdates: _totalHotUpdates,
                TotalRejections: _totalRejections);
        }
    }
}
