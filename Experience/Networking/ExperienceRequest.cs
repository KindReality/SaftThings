using System.Text.Json;

namespace Experience;

public sealed record ExperienceRequest
{
    public PhotoBooth.Networking.CommandPriority Priority { get; init; } = PhotoBooth.Networking.CommandPriority.Medium;
    [System.Text.Json.Serialization.JsonIgnore] public PhotoBooth.Networking.CommandPriority EffectivePriority => Loop || IsAmbient ? PhotoBooth.Networking.CommandPriority.Low : Priority;
    [System.Text.Json.Serialization.JsonIgnore] internal VideoPlaybackPriority? PriorityCoordinator { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] internal PhotoBooth.Networking.CommandPriority? BlockingPriority { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] internal Action<ExperienceRequest, string, string, PhotoBooth.Networking.CommandPriority>? PriorityRejected { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] internal PhotoBooth.Networking.BroadcastChain? Chain { get; init; }
    public PhotoBooth.Networking.CommandContext? Context { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool IsAmbient => Context?.IsAmbient == true;
    [System.Text.Json.Serialization.JsonIgnore] internal VideoPriorityLease? VideoPriority { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] internal Action<string>? VideoCompleted { get; init; }
    public string? CorrelationId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string? TargetDevice { get; init; }
    internal PhotoBooth.Diagnostics.RequestLogContext LogContext(string? path = null) => new()
    {
        Source = Source, Device = TargetDevice, Experience = Experience, Value = Value, Priority = EffectivePriority.ToString().ToLowerInvariant(),
        Scene = Context?.Scene, Playlist = Context?.Playlist, Item = Context?.Item, IsAmbient = IsAmbient, Roles = Roles, Path = path, CorrelationId = CorrelationId
    };
    public string Experience { get; init; } = "";
    public string Value { get; init; } = "";
    public bool Loop { get; init; }
    public double? PlaybackSpeed { get; init; }
    internal int? StartPositionMs { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public double EffectivePlaybackSpeed => PlaybackSpeed ?? 1;
    public string? Command { get; init; }
    public string? VisualType { get; init; }
    public double? TransitionSeconds { get; init; }
    public double? DelaySeconds { get; init; }
    public double? DurationSeconds { get; init; }
    internal Func<bool>? Expired { get; init; }
    public string? PlaybackRequestId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsStop => string.Equals(Command, "stop", StringComparison.OrdinalIgnoreCase);
    [System.Text.Json.Serialization.JsonIgnore] public bool IsFade => PhotoBooth.Networking.VideoFadeCommand.IsFade(Command);
    public string? Screen
    {
        get; init;
    }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ScreenId
    {
        get; init;
    }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ScreenName
    {
        get; init;
    }
    public string? DisplayName
    {
        get; init;
    }
    public string? AudioDevice
    {
        get; init;
    }
    public string? Roles { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool HasRoles => PhotoBooth.Networking.RoleList.ParseTargets(Roles).Length > 0;
    public string[]? AudioDevices
    {
        get; init;
    }
    public int? Channel
    {
        get; init;
    }
    public bool Mute
    {
        get; init;
    }
    public double? Volume
    {
        get; init;
    }
    [System.Text.Json.Serialization.JsonIgnore]
    public double VolumePercent => Volume ?? 100;
    public string? Source
    {
        get; init;
    }
    public string RequestId { get; init; } = "";

    public static ExperienceRequest Parse(ReadOnlySpan<byte> json)
        => Validate(JsonSerializer.Deserialize<ExperienceRequest>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new JsonException("Request must be an object."));

    internal static ExperienceRequest Parse(JsonElement json)
        => Validate(json.Deserialize<ExperienceRequest>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new JsonException("Request must be an object."));

    private static ExperienceRequest Validate(ExperienceRequest request)
    {
        request.Context?.Validate();
        PhotoBooth.Networking.RoleList.ParseTargets(request.Roles);
        if (string.Equals(request.Experience, "youtube", StringComparison.OrdinalIgnoreCase))
        {
            PhotoBooth.Networking.YouTubeCommand.Validate(JsonSerializer.SerializeToElement(request, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
            return request with { RequestId = RequestIdentity(request.RequestId) };
        }
        if (string.Equals(request.Experience, "background", StringComparison.OrdinalIgnoreCase))
        {
            PhotoBooth.Networking.BackgroundFadeCommand.Validate(JsonSerializer.SerializeToElement(request, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
            return request with { RequestId = RequestIdentity(request.RequestId) };
        }
        if (request.HasRoles && (request.IsStop || !string.IsNullOrWhiteSpace(request.Screen) || !string.IsNullOrWhiteSpace(request.DisplayName) ||
            !string.IsNullOrWhiteSpace(request.AudioDevice) || request.AudioDevices is not null))
            throw new ArgumentException("Role playback targets cannot include direct screen/display/audio targets or stop commands.");
        if (string.Equals(request.Experience, "visualization", StringComparison.OrdinalIgnoreCase))
        {
            if (request.HasRoles) throw new ArgumentException("Role playback supports video and audio experiences.");
            VisualizationCommand.Validate(request);
            return request with { RequestId = RequestIdentity(request.RequestId) };
        }
        if (!string.Equals(request.Experience, "video", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(request.Experience, "audio", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only video and audio experiences are supported.");
        if (request.Command is not null && !string.Equals(request.Command, "play", StringComparison.OrdinalIgnoreCase) && !request.IsStop && !request.IsFade)
            throw new ArgumentException("Video commands support play, stop, fadeIn or fadeOut.");
        if (request.IsFade) PhotoBooth.Networking.VideoFadeCommand.Validate(request.Experience, request.DurationSeconds, request.Loop);
        PhotoBooth.Networking.VideoPlaybackSpeed.Validate(request.EffectivePlaybackSpeed);
        if (request.PlaybackSpeed is not null && (!string.Equals(request.Experience, "video", StringComparison.OrdinalIgnoreCase) || request.IsStop || request.IsFade))
            throw new ArgumentException("playbackSpeed applies only to video playback commands.");
        if (request.IsStop && (!string.Equals(request.Experience, "video", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(request.PlaybackRequestId) || request.PlaybackRequestId.Length > 128 || request.Loop))
            throw new ArgumentException("Stopping video requires playbackRequestId and cannot enable looping.");
        if (!request.IsStop && request.PlaybackRequestId is not null)
            throw new ArgumentException("playbackRequestId is only used to stop an existing video.");
        if (request.Loop && !string.Equals(request.Experience, "video", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Looping is supported for video only.");
        if (!request.IsStop && !request.IsFade && string.IsNullOrWhiteSpace(request.Value))
            throw new ArgumentException("A media filename is required.");
        if (request.Channel is <= 0)
            throw new ArgumentException("Channel numbers start at 1.");
        if (request.AudioDevices is not null && (request.AudioDevices.Length is 0 or > 32 ||
            request.AudioDevices.Any(string.IsNullOrWhiteSpace) || !string.IsNullOrWhiteSpace(request.AudioDevice)))
            throw new ArgumentException("Supply either audioDevice or a nonempty audioDevices array of up to 32 names/IDs.");
        if (!double.IsFinite(request.VolumePercent) || request.VolumePercent is < 0 or > 100)
            throw new ArgumentException("Volume must be a percentage from 0 to 100.");
        return request with
        {
            RequestId = RequestIdentity(request.RequestId)
        };
    }
    private static string RequestIdentity(string? id) => string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id[..Math.Min(id.Length, 128)];
}
