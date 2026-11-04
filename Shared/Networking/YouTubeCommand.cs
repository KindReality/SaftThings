using System.Text.Json;

namespace PhotoBooth.Networking;

internal static class YouTubeCommand
{
    internal static void Validate(JsonElement body)
    {
        JsonElement Field(string key) => body.EnumerateObject().FirstOrDefault(p => p.Name.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;
        string? Text(string key) => Field(key) is { ValueKind: JsonValueKind.String } node ? node.GetString() : null;
        bool Supplied(string key) => Field(key).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
        var command = Text("command")?.ToLowerInvariant() ?? "play";
        if (command is not ("play" or "pause" or "resume" or "stop" or "restart")) throw new ArgumentException("YouTube commands support play, pause, resume, stop or restart.");
        if (command == "play") _ = YouTubeVideo.Parse(Text("value") ?? "");
        else if (!string.IsNullOrWhiteSpace(Text("value"))) throw new ArgumentException("YouTube controls act on the current/last video; only play accepts a URL or video ID.");
        if (!string.IsNullOrWhiteSpace(Text("screen")) || !string.IsNullOrWhiteSpace(Text("roles")) || !string.IsNullOrWhiteSpace(Text("audioDevice")) || Supplied("audioDevices"))
            throw new ArgumentException("YouTube is a background source; target it using device and displayName.");
        var volume = Field("volume");
        if (Supplied("volume") && (volume.ValueKind != JsonValueKind.Number || !volume.TryGetDouble(out var number) || !double.IsFinite(number) || number is < 0 or > 100))
            throw new ArgumentException("YouTube volume must be a percentage from 0 to 100.");
        if (Supplied("playbackSpeed") || Supplied("durationSeconds") || Supplied("channel"))
            throw new ArgumentException("YouTube playback does not accept playbackSpeed or durationSeconds.");
        foreach (var key in new[] { "loop", "mute" })
            if (Field(key).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.True or JsonValueKind.False)) throw new ArgumentException(key + " must be a boolean.");
        if (command != "play" && Field("loop").ValueKind == JsonValueKind.True) throw new ArgumentException("YouTube control commands cannot loop.");
    }
}
