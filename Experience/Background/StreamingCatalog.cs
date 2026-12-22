using System.IO;
using System.Text.Json;
using PhotoBooth.Configuration;
using PhotoBooth.Diagnostics;

namespace Experience;

internal sealed record StreamingProvider(string Id, string Label, string Url);
internal sealed record StreamingDisplay(string? DisplayAlias, bool SingleDisplay = false);
internal sealed record StreamingCatalog(StreamingProvider[] Providers, Dictionary<string, StreamingDisplay> DeviceTargets)
{
    internal static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly object LoadGate = new();

    internal static StreamingCatalog Load(string? deploymentRoot = null, string? localApplicationData = null)
    {
        var cache = Path.Combine(ApplicationPaths.DataRoot(localApplicationData), "Streaming", "catalog.json");
        lock (LoadGate)
        {
            string json;
            try
            {
                var deployed = Path.Combine(Path.GetDirectoryName(MachineConfigurationFiles.Resolve("Experience", deploymentRoot))!,
                    "streaming-catalog.json");
                json = File.ReadAllText(deployed);
            }
            catch (Exception error) when ((error is IOException or UnauthorizedAccessException or InvalidOperationException) && File.Exists(cache))
            {
                return Parse(File.ReadAllText(cache));
            }

            // A readable deployment is authoritative. An invalid catalog must fail before changing the offline cache.
            var catalog = Parse(json);
            try
            {
                if (File.Exists(cache) && File.ReadAllText(cache) == json) return catalog;

                Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
                var temporary = cache + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temporary, json);
                    File.Move(temporary, cache, overwrite: true);
                }
                finally
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // The cache is only for offline use; a temporarily inaccessible cache must not block a valid deployment.
                Telemetry.Warning("StreamingCatalogCacheUpdateFailed", new { Reason = error.Message });
            }
            return catalog;
        }
    }
    internal static StreamingCatalog Parse(string json)
    {
        var result = JsonSerializer.Deserialize<StreamingCatalog>(json, Json) ?? throw new ArgumentException("Streaming catalog is missing.");
        if (result.Providers is null || result.Providers.Length is 0 or > 16 || result.DeviceTargets is null)
            throw new ArgumentException("Invalid streaming catalog.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in result.Providers)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(provider.Id, "^[a-z0-9_]{1,40}$") || !ids.Add(provider.Id) ||
                string.IsNullOrWhiteSpace(provider.Label) || !Uri.TryCreate(provider.Url, UriKind.Absolute, out var uri) ||
                uri.Scheme != "https" || uri.UserInfo.Length != 0)
                throw new ArgumentException("Providers require unique IDs and HTTPS URLs without credentials.");
        }
        foreach (var target in result.DeviceTargets.Values)
            if (target.SingleDisplay == !string.IsNullOrWhiteSpace(target.DisplayAlias))
                throw new ArgumentException("Choose one named display or require a single display.");
        return result;
    }
    internal StreamingProvider Provider(string id) => Providers.FirstOrDefault(p => p.Id == id)
        ?? throw new ArgumentException("Unknown streaming provider.");
    internal string Display(ExperienceOptions settings, string[] connected)
    {
        var target = DeviceTargets.FirstOrDefault(p => p.Key.Equals(settings.EffectiveDeviceName, StringComparison.OrdinalIgnoreCase)).Value
            ?? throw new InvalidOperationException("This Experience has no configured streaming display.");
        if (target.SingleDisplay)
            return connected.Length == 1 ? connected[0] : throw new InvalidOperationException("Streaming requires exactly one connected display on this machine.");
        return OutputSelection.Display(target.DisplayAlias, null, connected, null, settings.DisplayAliases)
            ?? throw new InvalidOperationException($"Streaming display {target.DisplayAlias} is unavailable. No primary-display fallback was used.");
    }
}
