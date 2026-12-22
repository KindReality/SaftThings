using System.IO;
using System.Text.Json;
using PhotoBooth.Diagnostics;

namespace PhotoBooth.Configuration;

// Each machine owns its local configuration. The deployment share is a recoverable backup.
public sealed class ConfigurationBackup : IAsyncDisposable
{
    private readonly string _local, _backup;
    private readonly Action<string> _validate;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private string? _lastWarning;

    public ConfigurationBackup(string local, string backup, Action<string> validate, bool start = true)
    {
        _local = Path.GetFullPath(local);
        _backup = Path.GetFullPath(backup);
        _validate = validate;
        _worker = start ? Task.Run(RunAsync) : Task.CompletedTask;
    }

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { BackUp(); _lastWarning = null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
            {
                var operation = ex.Data["ConfigurationOperation"] as string ?? ex.TargetSite?.Name;
                var failedPath = ex.Data["ConfigurationPath"] as string ?? _backup;
                var warning = $"{operation}: {failedPath}: {ex.HResult:X8}";
                if (_lastWarning != warning)
                {
                    _lastWarning = warning;
                    Telemetry.Warning("ConfigurationBackupDeferred", new
                    {
                        Path = _backup, Operation = operation, FailedPath = failedPath,
                        HResult = $"0x{ex.HResult:X8}", Reason = ex.Message,
                        CleanupError = ex.Data["ConfigurationCleanupError"] as string
                    });
                }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(15), _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
        }
    }

    public void BackUp()
    {
        if (_stop.IsCancellationRequested || string.Equals(_local, _backup, StringComparison.OrdinalIgnoreCase)) return;

        var operation = "Read local configuration";
        var path = _local;
        try
        {
            byte[] local;
            try { local = ReadSnapshot(_local); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }

            operation = "Validate local configuration";
            using (var reader = new StreamReader(new MemoryStream(local)))
                _validate(reader.ReadToEnd());

            path = Path.GetDirectoryName(_backup)!;
            operation = "Ensure shared backup directory";
            Directory.CreateDirectory(path);
            path = _backup;
            operation = "Read shared backup";
            byte[]? previous;
            try { previous = ReadSnapshot(_backup); }
            catch (FileNotFoundException) { previous = null; }
            if (_stop.IsCancellationRequested || (previous is not null && local.AsSpan().SequenceEqual(previous))) return;

            if (previous is not null)
                WriteAtomic(_backup + ".bak", previous);

            if (_stop.IsCancellationRequested) return;
            WriteAtomic(_backup, local);
            Telemetry.Info("ConfigurationBackupUpdated", new { Path = _backup });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
        {
            if (!ex.Data.Contains("ConfigurationOperation"))
            {
                ex.Data["ConfigurationOperation"] = operation;
                ex.Data["ConfigurationPath"] = path;
            }
            throw;
        }
    }

    private static byte[] ReadSnapshot(string path)
    {
        // Do not obstruct atomic replacement by the local configuration editor.
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var snapshot = new MemoryStream();
        source.CopyTo(snapshot);
        return snapshot.ToArray();
    }

    private static void WriteAtomic(string path, byte[] contents)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var operation = "Create and flush backup staging file";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(contents);
                stream.Flush(true);
            }
            operation = "Rename staged configuration backup";
            // A same-directory rename avoids merging security descriptors on an SMB share.
            // Its destination inherits the directory's configured access rules.
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ex.Data["ConfigurationOperation"] = operation;
            ex.Data["ConfigurationPath"] = path;
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                ex.Data["ConfigurationCleanupError"] = cleanup.Message;
            }
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        // Native UNC IO cannot be cancelled. Never hold application shutdown waiting for it.
        if (await Task.WhenAny(_worker, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false) == _worker)
        {
            await _worker.ConfigureAwait(false);
            _stop.Dispose();
        }
        else _ = _worker.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
    }
}
