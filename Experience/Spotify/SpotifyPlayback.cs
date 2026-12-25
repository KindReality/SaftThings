using System.Text.Json;

namespace Experience;

// Account playback and the local Windows process are independent: Connect may
// be playing on a phone or speaker even when Spotify is running on this PC.
internal sealed record SpotifyPlayback
{
    internal static readonly SpotifyPlayback Empty = new();
    public bool Playing { get; init; }
    public string? Type { get; init; }
    public string? ItemId { get; init; }
    public string? LinkedFromId { get; init; }
    public string? Isrc { get; init; }
    public string? Title { get; init; }
    public string? Artist { get; init; }
    public string? Album { get; init; }
    public string? Artwork { get; init; }
    public bool? Shuffle { get; init; }
    public bool ShuffleRestricted { get; init; }
    public string? ContextUri { get; init; }
    public string? Repeat { get; init; }
    public double? PositionSeconds { get; init; }
    public double? DurationSeconds { get; init; }
    public string? DeviceId { get; init; }
    public string? DeviceName { get; init; }
    public string? DeviceType { get; init; }
    public bool DeviceActive { get; init; }
    public bool DeviceRestricted { get; init; }
    internal int? DeviceVolumePercent { get; init; }

    internal bool SameSelection(SpotifyPlayback other) =>
        this with { PositionSeconds = null, DeviceVolumePercent = null } ==
        other with { PositionSeconds = null, DeviceVolumePercent = null };

    internal static int? ReadVolumePercent(JsonElement device) => device.ValueKind == JsonValueKind.Object &&
        device.TryGetProperty("volume_percent", out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var percent) && percent is >= 0 and <= 100 ? percent : null;

    internal static string? TrackId(string? value)
    {
        if (value?.StartsWith("spotify:track:", StringComparison.Ordinal) == true) value = value[14..];
        return value is { Length: 22 } && value.All(char.IsAsciiLetterOrDigit) ? value : null;
    }

    internal static string? RecordingCode(string? value) => value is { Length: 12 } &&
        value.Take(2).All(char.IsAsciiLetter) && value.Skip(2).Take(3).All(char.IsAsciiLetterOrDigit) &&
        value.Skip(5).All(char.IsAsciiDigit) ? value.ToUpperInvariant() : null;

    internal static SpotifyPlayback Parse(JsonElement root)
    {
        static JsonElement Field(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;
        static string? Text(JsonElement value, string name) => Field(value, name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
        static bool Flag(JsonElement value, string name) => Field(value, name).ValueKind == JsonValueKind.True;
        static double? Seconds(JsonElement value, string name) => Field(value, name) is { ValueKind: JsonValueKind.Number } field && field.TryGetDouble(out var number) && double.IsFinite(number) && number >= 0 ? number / 1000 : null;
        var item = Field(root, "item");
        var device = Field(root, "device");
        var artists = Field(item, "artists");
        var images = Field(Field(item, "album"), "images");
        var artwork = images.ValueKind == JsonValueKind.Array ? Text(images.EnumerateArray().FirstOrDefault(), "url") : null;
        var artist = artists.ValueKind == JsonValueKind.Array
            ? string.Join(", ", artists.EnumerateArray().Select(a => Text(a, "name")).Where(n => !string.IsNullOrEmpty(n)))
            : Text(Field(item, "show"), "name");
        return new()
        {
            Playing = Flag(root, "is_playing"), Type = Text(root, "currently_playing_type"),
            ItemId = Text(item, "uri") ?? Text(item, "id"),
            LinkedFromId = TrackId(Text(Field(item, "linked_from"), "id") ?? Text(Field(item, "linked_from"), "uri")),
            Isrc = RecordingCode(Text(Field(item, "external_ids"), "isrc")), Title = Text(item, "name"), Artist = artist,
            Artwork = artwork, Shuffle = Field(root, "shuffle_state").ValueKind switch
            {
                JsonValueKind.True => true, JsonValueKind.False => false, _ => null
            },
            ShuffleRestricted = Flag(Field(Field(root, "actions"), "disallows"), "toggling_shuffle"),
            ContextUri = Text(Field(root, "context"), "uri"),
            Repeat = Text(root, "repeat_state"),
            Album = Text(Field(item, "album"), "name"), PositionSeconds = Seconds(root, "progress_ms"), DurationSeconds = Seconds(item, "duration_ms"),
            DeviceId = Text(device, "id"), DeviceName = Text(device, "name"), DeviceType = Text(device, "type"),
            DeviceActive = Flag(device, "is_active"), DeviceRestricted = Flag(device, "is_restricted"),
            DeviceVolumePercent = ReadVolumePercent(device)
        };
    }
}

internal sealed record SpotifyMonitorStatus
{
    public bool Enabled { get; init; }
    public bool ApplicationRunning { get; init; }
    public int[] ProcessIds { get; init; } = [];
    public string Connection { get; init; } = "NotConnected";
    public bool PlaybackStale { get; init; } = true;
    public DateTimeOffset? LastCheckedUtc { get; init; }
    public DateTimeOffset? LastSuccessUtc { get; init; }
    public DateTimeOffset? NextCheckUtc { get; init; }
    public SpotifyPlayback Playback { get; init; } = SpotifyPlayback.Empty;
}
