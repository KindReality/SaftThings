using System.Text.Json;

namespace PhotoBooth.Networking;

internal static class BackgroundFadeCommand
{
    internal static void Validate(JsonElement body)
    {
        string? Text(string key) => body.EnumerateObject().FirstOrDefault(p => p.Name.Equals(key, StringComparison.OrdinalIgnoreCase)).Value is { ValueKind: JsonValueKind.String } node ? node.GetString() : null;
        var duration = body.EnumerateObject().FirstOrDefault(p => p.Name.Equals("durationSeconds", StringComparison.OrdinalIgnoreCase)).Value;
        if (!string.Equals(Text("experience"), "background", StringComparison.OrdinalIgnoreCase) || !VideoFadeCommand.IsFade(Text("command")) ||
            duration.ValueKind != JsonValueKind.Number || !duration.TryGetDouble(out var seconds) || !double.IsFinite(seconds) || seconds is < 0 or > 86400)
            throw new ArgumentException("Background fadeIn/fadeOut requires durationSeconds from 0 to 86400.");
        if (!string.IsNullOrWhiteSpace(Text("value")) || !string.IsNullOrWhiteSpace(Text("screen")) || !string.IsNullOrWhiteSpace(Text("roles")))
            throw new ArgumentException("Background fades target displays, not media files, roles or individual screens.");
        if (body.EnumerateObject().Any(p => p.Name.Equals("loop", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind != JsonValueKind.False))
            throw new ArgumentException("Background fades cannot loop.");
    }
}
