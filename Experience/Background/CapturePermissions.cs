using System.IO;
using System.Text.Json.Nodes;

namespace Experience;

internal static class CapturePermissions
{
    // Only the owned loopback origin, only in Capture's dedicated browser profile.
    internal static void Prepare(string profile, string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != "http" || uri.Host != "127.0.0.1" || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
            throw new ArgumentException("Capture permissions require the local capture-page origin.");
        var folder = Path.Combine(profile, "Default"); Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "Preferences");
        var root = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new IOException("Invalid capture browser preferences.") : new JsonObject();
        static JsonObject Object(JsonObject parent, string key)
        {
            if (parent[key] is JsonObject value) return value;
            if (parent[key] is not null) throw new IOException("Invalid capture browser permissions.");
            var created = new JsonObject(); parent[key] = created; return created;
        }
        var exceptions = Object(Object(Object(root, "profile"), "content_settings"), "exceptions");
        foreach (var kind in new[] { "media_stream_camera", "media_stream_mic" })
        {
            var rules = Object(exceptions, kind);
            foreach (var key in rules.Select(p => p.Key).Where(k => k.StartsWith("http://127.0.0.1:", StringComparison.Ordinal)).ToArray()) rules.Remove(key);
            rules[origin + ",*"] = new JsonObject { ["setting"] = 1 };
        }
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, root.ToJsonString());
            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
