namespace Ludots.TslMaterial.Raylib;

/// <summary>
/// Watches a material directory for program.tslbc writes and triggers zero-recompile SSBO hot-updates.
/// </summary>
public sealed class RaylibTslHotReloader : IDisposable
{
    private readonly RaylibTslMaterialHost _host;
    private readonly ulong _materialHandle;
    private readonly string _bytecodePath;
    private readonly FileSystemWatcher _watcher;
    private readonly Action<Exception>? _onError;
    private int _reloadCount;
    private bool _disposed;

    public RaylibTslHotReloader(
        RaylibTslMaterialHost host,
        ulong materialHandle,
        string bytecodeFilePath,
        Action<Exception>? onError = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _materialHandle = materialHandle;
        _bytecodePath = Path.GetFullPath(bytecodeFilePath);
        _onError = onError;

        string dir = Path.GetDirectoryName(_bytecodePath)
            ?? throw new ArgumentException("Invalid bytecode path.", nameof(bytecodeFilePath));
        string file = Path.GetFileName(_bytecodePath);

        _watcher = new FileSystemWatcher(dir, file)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime | NotifyFilters.FileName,
            EnableRaisingEvents = true,
        };
        _watcher.Changed += OnFileChanged;
        _watcher.Created += OnFileChanged;
        _watcher.Renamed += OnFileChanged;
    }

    public int ReloadCount => Volatile.Read(ref _reloadCount);

    public bool TryReloadNow()
    {
        if (_disposed || !File.Exists(_bytecodePath)) return false;
        try
        {
            byte[] bytes = ReadWithRetry(_bytecodePath);
            if (bytes.Length < TslBytecodeProtocol.HeaderBytes) return false;
            _host.UpdateBytecodeHot(_materialHandle, bytes);
            Interlocked.Increment(ref _reloadCount);
            return true;
        }
        catch (Exception ex)
        {
            _onError?.Invoke(ex);
            return false;
        }
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e) => TryReloadNow();

    private static byte[] ReadWithRetry(string path)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try { return File.ReadAllBytes(path); }
            catch (IOException) when (attempt < 4) { Thread.Sleep(15); }
        }
        return File.ReadAllBytes(path);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
    }
}
