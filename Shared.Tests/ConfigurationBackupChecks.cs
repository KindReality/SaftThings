using System.Text;
using System.Text.Json;
using PhotoBooth.Configuration;

internal static class ConfigurationBackupChecks
{
    internal static async Task Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "SaftConfiguration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var local = Path.Combine(root, "local", "settings.json");
        var shared = Path.Combine(root, "share", "Configuration", "Experience", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        void Validate(string json) { using var document = JsonDocument.Parse(json); }
        void Check(bool value, string message) { if (!value) throw new Exception(message); }
        try
        {
            File.WriteAllText(local, "{\"Value\":1}");
            File.WriteAllText(local + ".sync.json", "legacy baseline must remain untouched");
            await using (var backup = new ConfigurationBackup(local, shared, Validate, start: false))
            {
                backup.BackUp();
                Check(File.ReadAllBytes(shared).SequenceEqual(File.ReadAllBytes(local)), "A fresh backup was not created.");

                File.SetLastWriteTimeUtc(shared, DateTime.UtcNow.AddMinutes(-5));
                var previousWriteTime = File.GetLastWriteTimeUtc(shared);
                backup.BackUp();
                Check(File.GetLastWriteTimeUtc(shared) == previousWriteTime, "Identical settings were unnecessarily rewritten.");
                Check(!File.Exists(shared + ".bak"), "An unchanged backup produced an unnecessary previous copy.");

                File.WriteAllText(local, "{\"Value\":2}");
                backup.BackUp();
                Check(File.ReadAllText(shared) == File.ReadAllText(local), "A local edit did not reach the backup.");
                Check(File.ReadAllText(shared + ".bak").Contains(":1"), "The previous published configuration was lost.");

                File.WriteAllText(shared, "{\"Value\":3}\r\n", new UTF8Encoding(true));
                var previousRemoteBytes = File.ReadAllBytes(shared);
                backup.BackUp();
                Check(File.ReadAllText(local).Contains(":2"), "A newer shared configuration overwrote local settings.");
                Check(File.ReadAllBytes(shared + ".bak").SequenceEqual(previousRemoteBytes), "Previous shared bytes were not retained exactly.");

                File.WriteAllText(shared, "invalid json");
                backup.BackUp();
                Check(File.ReadAllText(local).Contains(":2"), "An invalid shared configuration damaged local settings.");
                Check(File.ReadAllText(shared + ".bak") == "invalid json", "An invalid previous backup was discarded.");

                File.WriteAllText(local, "invalid local json");
                try { backup.BackUp(); throw new Exception("Invalid local configuration was published."); }
                catch (JsonException) { }
                Check(File.ReadAllText(shared).Contains(":2"), "Invalid local text damaged the working backup.");
                File.Delete(local);
                backup.BackUp();
                Check(File.ReadAllText(shared).Contains(":2"), "A missing local file damaged the backup.");
            }

            // Reboot with different local and shared files: local remains authoritative.
            File.WriteAllText(local, "{\"Value\":4}");
            File.WriteAllText(shared, "{\"Value\":5}");
            await using (var backup = new ConfigurationBackup(local, shared, Validate, start: false))
            {
                using (new FileStream(shared + ".lock", FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                    backup.BackUp();
                Check(File.ReadAllText(local).Contains(":4"), "A remote edit won after restarting.");
                Check(File.ReadAllText(shared).Contains(":4"), "Local settings were blocked by the old shared lock.");
                Check(File.ReadAllText(shared + ".bak").Contains(":5"), "The old remote configuration was lost.");
                Check(File.ReadAllText(local + ".sync.json") == "legacy baseline must remain untouched", "Legacy replication metadata was modified.");

                File.WriteAllText(local, "{\"Value\":6}");
                using (new FileStream(shared, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    try { backup.BackUp(); throw new Exception("A locked backup was replaced."); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Check(ex.Data["ConfigurationOperation"] as string == "Rename staged configuration backup", "The failed backup operation was not identified.");
                        Check(ex.Data["ConfigurationPath"] as string == shared, "The failed backup path was not identified.");
                    }
                    Check(File.ReadAllText(shared).Contains(":4"), "A failed replacement damaged the existing backup.");
                    Check(File.ReadAllText(shared + ".bak").Contains(":4"), "A failed replacement lost the previous shared bytes.");
                    Check(File.ReadAllText(local).Contains(":6"), "A backup failure changed local settings.");
                    Check(!Directory.EnumerateFiles(Path.GetDirectoryName(shared)!, "*.tmp").Any(), "A failed replacement left a temporary file behind.");
                }
                backup.BackUp();
                Check(File.ReadAllText(shared).Contains(":6"), "Backup did not resume after a sharing failure.");
            }

            var unavailable = Path.Combine(root, "unavailable");
            var offlineBackup = Path.Combine(unavailable, "settings.json");
            File.WriteAllText(unavailable, "unavailable parent");
            await using (var backup = new ConfigurationBackup(local, offlineBackup, Validate, start: false))
            {
                try { backup.BackUp(); throw new Exception("An unavailable backup destination was accepted."); }
                catch (IOException) { }
                Check(File.ReadAllText(local).Contains(":6"), "An unavailable backup damaged local configuration.");
                File.WriteAllText(local, "{\"Value\":7}");
                File.Delete(unavailable);
                backup.BackUp();
                Check(File.ReadAllText(offlineBackup).Contains(":7"), "An offline local edit was not backed up on reconnection.");
            }

            Console.WriteLine("PASS local configuration authority, first backup, exact previous bytes, offline edits and retry, invalid configuration handling, unchanged backups and locked destination.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
