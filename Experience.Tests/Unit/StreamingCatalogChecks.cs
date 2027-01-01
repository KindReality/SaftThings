using System.Text.Json;
using Experience;
using PhotoBooth.Configuration;

internal static class StreamingCatalogChecks
{
    internal static void Run()
    {
        Check(BroadcastTvPlayer.ChannelUri("4.1").AbsoluteUri == "http://hdhomerun.local:5004/auto/v4.1",
            "TV channel numbers resolve to the configured local tuner.");
        foreach (var invalid in new[] { "4", "4.1?x=1", "https://example.com", "4.1/../", "4.1\n" })
        {
            try { BroadcastTvPlayer.ChannelUri(invalid); throw new Exception("Invalid TV channel was accepted."); }
            catch (ArgumentException) { }
        }
        using (var decoder = new LibVLCSharp.Shared.LibVLC()) { }
        Console.WriteLine("PASS The packaged broadcast video decoder loads without contacting the tuner.");
        var closedTv = new BroadcastTvPlayer.TvWindow();
        closedTv.Dispose();
        closedTv.Place(new System.Drawing.Rectangle(0, 0, 320, 180), 0);
        Check(!closedTv.IsHandleCreated, "Refreshing a closed TV window does not recreate its handle or crash Experience.");
        var root = Path.Combine(Path.GetTempPath(), "StreamingCatalogChecks-" + Guid.NewGuid().ToString("N"));
        var deployment = Path.Combine(root, "Deployment");
        var local = Path.Combine(root, "AppData");
        var deployed = Path.Combine(deployment, "Configuration", "Experience", "streaming-catalog.json");
        var cache = Path.Combine(ApplicationPaths.DataRoot(local), "Streaming", "catalog.json");
        const string original = """
            {"providers":[{"id":"netflix","label":"Original","url":"https://www.netflix.com/browse"}],"deviceTargets":{"BETA":{"singleDisplay":true}}}
            """;
        var updated = original.Replace("Original", "Updated");
        Directory.CreateDirectory(Path.GetDirectoryName(deployed)!);
        try
        {
            File.WriteAllText(deployed, original);
            var catalog = StreamingCatalog.Load(deployment, local);
            Check(catalog.Provider("netflix").Label == "Original" && catalog.DeviceTargets["BETA"].SingleDisplay,
                "A fresh installation loads the deployed catalog and BETA display target.");
            Check(File.ReadAllText(cache) == original, "The first valid deployment creates the local offline cache.");

            var oldWriteTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(cache, oldWriteTime);
            StreamingCatalog.Load(deployment, local);
            Check(File.GetLastWriteTimeUtc(cache) == oldWriteTime, "An unchanged deployment does not rewrite the cache.");

            File.SetLastWriteTimeUtc(cache, oldWriteTime.AddYears(4));
            File.WriteAllText(deployed, updated);
            Check(StreamingCatalog.Load(deployment, local).Provider("netflix").Label == "Updated" && File.ReadAllText(cache) == updated,
                "An updated deployment replaces a stale cache regardless of its modification time.");

            File.WriteAllText(cache, "corrupt cache");
            Check(StreamingCatalog.Load(deployment, local).Provider("netflix").Label == "Updated" && File.ReadAllText(cache) == updated,
                "A valid deployment also repairs a corrupted local cache.");

            File.WriteAllText(deployed, original);
            using (var lockedCache = File.Open(cache, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(StreamingCatalog.Load(deployment, local).Provider("netflix").Label == "Original",
                    "A locked cache does not prevent use of the valid deployed catalog.");
            File.WriteAllText(deployed, updated);

            var validWriteTime = File.GetLastWriteTimeUtc(cache);
            File.WriteAllText(deployed, "{");
            try { StreamingCatalog.Load(deployment, local); throw new Exception("Malformed deployment was accepted."); }
            catch (JsonException) { }
            File.WriteAllText(deployed, original.Replace("https://", "http://"));
            try { StreamingCatalog.Load(deployment, local); throw new Exception("Invalid provider was accepted."); }
            catch (ArgumentException) { }
            Check(File.ReadAllText(cache) == updated && File.GetLastWriteTimeUtc(cache) == validWriteTime,
                "Invalid deployed JSON or provider data fails without changing the validated cache.");

            File.Delete(deployed);
            Check(StreamingCatalog.Load(deployment, local).Provider("netflix").Label == "Updated",
                "Missing deployment catalog falls back to the most recent valid cache.");
            Check(StreamingCatalog.Load(Path.Combine(root, "Offline"), local).Provider("netflix").Label == "Updated",
                "An unavailable deployment directory still permits cached streaming.");
            Check(StreamingCatalog.Load("relative-root", local).Provider("netflix").Label == "Updated",
                "An unavailable deployment root setting still permits cached streaming.");

            var freshLocal = Path.Combine(root, "FreshAppData");
            try { StreamingCatalog.Load(deployment, freshLocal); throw new Exception("Missing catalog was accepted."); }
            catch (IOException) { }
            Check(!File.Exists(Path.Combine(ApplicationPaths.DataRoot(freshLocal), "Streaming", "catalog.json")),
                "The first launch fails clearly when neither catalog exists and creates no invalid cache.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }
}
