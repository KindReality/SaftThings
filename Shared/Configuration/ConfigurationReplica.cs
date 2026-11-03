using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PhotoBooth.Diagnostics;

namespace PhotoBooth.Configuration;

// The UI watches the local file. All potentially blocking share IO stays on this worker.
// A persisted baseline distinguishes remote edits from offline local edits after reboot.
public sealed class ConfigurationReplica : IAsyncDisposable
{
    private readonly string _local, _shared;
    private readonly Action<string> _validate;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private string? _lastWarning;

    public ConfigurationReplica(string local, string shared, Action<string> validate, bool start = true)
    {
        _local = Path.GetFullPath(local); _shared = Path.GetFullPath(shared); _validate = validate;
        _worker = start ? Task.Run(RunAsync) : Task.CompletedTask;
    }

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { Synchronize(); _lastWarning = null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
            {
                if (_lastWarning != ex.Message)
                {
                    _lastWarning = ex.Message;
                    Telemetry.Warning("ConfigurationSyncDeferred", new { Path = _shared, Reason = ex.Message, UsingLocalCache = true });
                }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(1), _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
        }
    }

    public void Synchronize()
    {
        if (_stop.IsCancellationRequested || !File.Exists(_local)) return;
        var local = File.ReadAllText(_local); _validate(local);
        if (!Directory.Exists(Path.GetDirectoryName(_shared)))
            throw new DirectoryNotFoundException("Shared configuration is not ready. Retained the local cache; run install.cmd to initialize a new installation.");
        using var lease = new FileStream(_shared + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (_stop.IsCancellationRequested) return;
        var baseline = ReadBaseline();
        var localHash = Hash(local);
        if (!File.Exists(_shared))
        {
            // Only onboarding creates shared files. A missing file might still be
            // unavailable during publication or share repair; creating defaults
            // now could replace the user's configuration.
            throw new IOException("Shared configuration is missing; retained the local cache. Restore/synchronize the shared file, or run install.cmd for a new installation.");
        }
        var shared = File.ReadAllText(_shared); _validate(shared);
        var sharedHash = Hash(shared);
        if (localHash == sharedHash) { if (baseline != localHash) SaveBaseline(localHash); return; }
        if (baseline is not null && sharedHash == baseline)
        {
            // Verify the UI did not change its file during the share read.
            if (Hash(File.ReadAllText(_local)) != localHash) return;
            if (_stop.IsCancellationRequested) return;
            WriteAtomic(_shared, local); SaveBaseline(localHash);
            Telemetry.Info("ConfigurationPublished", new { Path = _shared });
            return;
        }
        // A remote edit wins a true conflict, preserving the other version explicitly.
        // Hold the same local write lock used by the app store to avoid losing a UI edit.
        using var localLease = new FileStream(_local + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (Hash(File.ReadAllText(_local)) != localHash || _stop.IsCancellationRequested) return;
        if (baseline != localHash)
        {
            var conflict = _local + ".conflict-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffff") + ".json";
            File.WriteAllText(conflict, local, new UTF8Encoding(false));
            Telemetry.Warning("ConfigurationSyncConflict", new { Shared = _shared, PreservedLocal = conflict });
        }
        WriteAtomic(_local, shared); SaveBaseline(sharedHash);
        Telemetry.Info("ConfigurationCacheUpdated", new { Source = _shared, Path = _local });
    }

    private string? ReadBaseline()
    {
        var path = _local + ".sync.json";
        if (!File.Exists(path)) return null;
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        return json.RootElement.GetProperty("Source").GetString()?.Equals(_shared, StringComparison.OrdinalIgnoreCase) == true
            ? json.RootElement.GetProperty("Hash").GetString() : null;
    }
    private void SaveBaseline(string hash) => WriteAtomic(_local + ".sync.json", JsonSerializer.Serialize(new { Source = _shared, Hash = hash }));
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.TrimStart('\uFEFF'))));
    private static void WriteAtomic(string path, string json)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(Encoding.UTF8.GetBytes(json)); stream.Flush(true); }
            if (File.Exists(path)) File.Replace(temporary, path, path + ".bak");
            else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        // Native UNC IO cannot be cancelled. Never hold application shutdown waiting for it.
        if (await Task.WhenAny(_worker, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false) == _worker)
        { await _worker.ConfigureAwait(false); _stop.Dispose(); }
        else _ = _worker.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
    }
}
