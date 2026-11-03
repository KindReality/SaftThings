using System.Text.Json;
using PhotoBooth.Configuration;

internal static class ConfigurationReplicaChecks
{
    internal static async Task Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "SaftConfiguration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var local = Path.Combine(root, "local", "settings.json");
        var shared = Path.Combine(root, "share", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        void Validate(string json) { using var document = JsonDocument.Parse(json); }
        void Check(bool value, string message) { if (!value) throw new Exception(message); }
        try
        {
            File.WriteAllText(local, "{\"Value\":1}");
            await using (var replica = new ConfigurationReplica(local, shared, Validate, start: false))
            {
                try { replica.Synchronize(); throw new Exception("An uninitialized source was silently populated with defaults."); }
                catch (DirectoryNotFoundException) { }
                Directory.CreateDirectory(Path.GetDirectoryName(shared)!);
                try { replica.Synchronize(); throw new Exception("A not-yet-synced shared file was overwritten by defaults."); }
                catch (IOException) { }
                File.Copy(local, shared); // Onboarding prepares the initial shared copy.
                replica.Synchronize();
                Check(File.ReadAllText(shared) == File.ReadAllText(local), "Initial cache was not published.");
                File.WriteAllText(local, "{\"Value\":2}"); replica.Synchronize();
                Check(File.ReadAllText(shared).Contains(":2"), "Local edit did not reach the share.");
                File.WriteAllText(shared, "{\"Value\":3}"); replica.Synchronize();
                Check(File.ReadAllText(local).Contains(":3"), "Remote edit did not reach the live cache.");
                File.WriteAllText(shared, "invalid json");
                try { replica.Synchronize(); throw new Exception("Invalid shared configuration was accepted."); }
                catch (JsonException) { }
                Check(File.ReadAllText(local).Contains(":3"), "Invalid remote edit damaged the local cache.");
                File.WriteAllText(shared, "{\"Value\":3}");
            }
            // A reboot must retain the baseline and preserve conflicting offline edits.
            File.WriteAllText(local, "{\"Value\":4}");
            File.WriteAllText(shared, "{\"Value\":5}");
            await using (var replica = new ConfigurationReplica(local, shared, Validate, start: false))
            {
                replica.Synchronize();
                Check(File.ReadAllText(local).Contains(":5"), "Shared authority did not resolve the conflict.");
                var conflicts = Directory.GetFiles(Path.GetDirectoryName(local)!, "*.conflict-*.json");
                Check(conflicts.Length == 1 && File.ReadAllText(conflicts[0]).Contains(":4"), "Offline edit was not preserved.");
                File.Delete(shared);
                try { replica.Synchronize(); throw new Exception("Missing known share file was silently recreated."); }
                catch (IOException) { }
                Check(File.ReadAllText(local).Contains(":5"), "Missing share removed the offline cache.");
                File.WriteAllText(shared, "{\"Value\":5}");
                File.WriteAllText(local, "{\"Value\":6}");
                using (new FileStream(shared + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    try { replica.Synchronize(); throw new Exception("Concurrent shared editor was not respected."); }
                    catch (IOException) { }
                }
                replica.Synchronize();
                Check(File.ReadAllText(shared).Contains(":6"), "Synchronization did not resume after a sharing conflict.");
            }
            Console.WriteLine("PASS local/remote edits, persisted baseline, offline conflicts, invalid edits, missing source retention and editor locking.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
