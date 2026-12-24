using System.Text.Json;

namespace PhotoBooth.Networking;

internal sealed record TextDisplayFollowUp(string Value, double DurationSeconds);

internal sealed record TextDisplayEvent(string Value, double DurationSeconds, string? DisplayName,
    TextDisplayFollowUp? FollowUp, string? TrackKey)
{
    internal const string Name = "text.display";
    internal const int MaximumTextLength = 320;
    internal const int DefaultDurationSeconds = 10;
    internal const int MaximumDurationSeconds = 120;

    internal static bool IsTextDisplay(JsonElement body) =>
        Field(body, "event") is { ValueKind: JsonValueKind.String } value &&
        string.Equals(value.GetString(), Name, StringComparison.OrdinalIgnoreCase);

    internal static TextDisplayEvent Parse(JsonElement body)
    {
        if (!IsTextDisplay(body) || !string.Equals(OptionalText(body, "input"), "text", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Text display events require input 'text' and event 'text.display'.");

        var display = OptionalText(body, "displayName")?.Trim();
        if (display is { Length: > 128 } || display?.Any(char.IsControl) == true)
            throw new ArgumentException("Text display requires a valid display name, alias or '*'.");
        if (display?.Length == 0) display = null;

        var trackKey = OptionalText(body, "trackKey");
        if (trackKey is not null && (trackKey.Length != 32 || trackKey.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))))
            throw new ArgumentException("Text display trackKey must contain 32 lowercase hexadecimal characters.");

        TextDisplayFollowUp? followUp = Field(body, "followUp") switch
        {
            { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
            { ValueKind: JsonValueKind.Object } next => new(RequiredValue(next), Duration(next)),
            _ => throw new ArgumentException("Text display followUp must be an object.")
        };
        return new(RequiredValue(body), Duration(body), display, followUp, trackKey);
    }

    private static string RequiredValue(JsonElement body)
    {
        var value = OptionalText(body, "value")?.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\t', ' ').Trim();
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumTextLength ||
            value.Count(c => c == '\n') > 7 || value.Any(c => c != '\n' && char.IsControl(c)))
            throw new ArgumentException($"Enter up to {MaximumTextLength} plain text characters on up to eight lines.");
        return value;
    }

    private static double Duration(JsonElement body)
    {
        var value = Field(body, "durationSeconds");
        if (value.ValueKind == JsonValueKind.Undefined) return DefaultDurationSeconds;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var seconds) || !double.IsFinite(seconds) ||
            seconds is < 1 or > MaximumDurationSeconds)
            throw new ArgumentException($"Text duration must be from 1 to {MaximumDurationSeconds} seconds.");
        return seconds;
    }

    private static string? OptionalText(JsonElement body, string name) => Field(body, name) switch
    {
        { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
        { ValueKind: JsonValueKind.String } value => value.GetString(),
        _ => throw new ArgumentException($"Text display {name} must be a string.")
    };

    private static JsonElement Field(JsonElement body, string name) => body.ValueKind == JsonValueKind.Object
        ? body.EnumerateObject().FirstOrDefault(property => property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value : default;
}
