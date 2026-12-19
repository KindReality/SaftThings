namespace Experience;

public sealed record ExperienceOptions : PhotoBooth.Networking.BroadcastOptions
{
    public PhotoBooth.Networking.ExternalDeviceOptions[] ExternalDevices { get; init; } = [];
    public int InventoryPort { get; init; } = 54245;
    public int ConfigurationVersion { get; init; } = ConfigurationSchema.CurrentVersion;
    public string? DefaultDisplayName
    {
        get; init;
    }
    public Dictionary<string, string> DisplayAliases { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, DisplayBackgroundOptions> DisplayBackgrounds { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public string? DefaultAudioDevice
    {
        get; init;
    }
    public Dictionary<string, string[]> VirtualAudioDevices { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, AudioDeviceOptions> AudioDevices { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    // Additional downstream delay not reported by WASAPI (TV DSP, wireless receivers, etc.).
    public Dictionary<string, double> AudioDeviceLatencyMilliseconds { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public bool DeveloperMode
    {
        get; init;
    }
    [System.Text.Json.Serialization.JsonPropertyName("configurationMode")]
    public bool ConfigurationMode
    {
        get; init;
    }
    public bool CalibrationGridEnabled { get; init; } = true;
    public RendererRecoveryOptions RendererRecovery { get; init; } = new();
    // Diagnostic A/B switch. Rendering remains on D3D11; an application restart applies changes.
    public bool SoftwareVideoDecoding { get; init; }
    public bool GraphicsDebugLayerEnabled { get; init; } =
#if DEBUG
        true;
#else
        false;
#endif
    public double PointHitDiameterPercent { get; init; } = 5;
    public Dictionary<string, List<ScreenOptions>> DisplayScreens { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, PhotoBooth.Networking.ControllerSharedDefinitions> ControllerDefinitions { get; init; } = new();
    public IReadOnlyList<ScreenOptions> ScreensFor(string display) => DisplayScreens.FirstOrDefault(p =>
        string.Equals(p.Key, display, StringComparison.OrdinalIgnoreCase)).Value ??
        [new ScreenOptions { Points = Points }];
    public PointOptions PointsFor(string display, string? screenId = null) =>
        ScreensFor(display).FirstOrDefault(s => screenId is null || s.Id.Equals(screenId, StringComparison.OrdinalIgnoreCase))?.Points ?? Points;
    public double TransitionInSeconds { get; init; } = 0.5;
    public double TransitionOutSeconds { get; init; } = 3;
    public double AudioTransitionInSeconds { get; init; } = 0.5;
    public double AudioTransitionOutSeconds { get; init; } = 3;
    public string VideoDirectory { get; init; } = "Media";
    public string AudioDirectory { get; init; } = "Media";
    public LocalControllerOptions LocalController { get; init; } = new();
    public bool ControllerSupervisionEnabled { get; init; } = true;
    public PointOptions Points { get; init; } = new();
    public VisualizationOptions Visualization { get; init; } = new();
    public HomeAssistantOptions HomeAssistant { get; init; } = new();
    public CaptureOptions Capture { get; init; } = new();
    public YouTubeOptions YouTube { get; init; } = new();
    public SpotifyOptions Spotify { get; init; } = new();
    public BlackKeyOptions BlackKey { get; init; } = new();

    public void Validate()
    {
        PhotoBooth.Networking.ExternalDeviceOptions.Validate(ExternalDevices);
        if (Spotify is null) throw new ArgumentException("Spotify settings cannot be null.");
        Spotify.Validate();
        if (HomeAssistant is null) throw new ArgumentException("HomeAssistant settings cannot be null.");
        HomeAssistant.Validate();
        if (Capture is null) throw new ArgumentException("Capture settings cannot be null.");
        Capture.Validate();
        if (YouTube is null) throw new ArgumentException("YouTube settings cannot be null.");
        YouTube.Validate();
        if (RendererRecovery is null) throw new ArgumentException("RendererRecovery must be an object.");
        RendererRecovery.Validate();
        ValidateNetwork();
        if (InventoryPort is < 1 or > 65535) throw new ArgumentException("InventoryPort must be between 1 and 65535.");
        if (Visualization is null) throw new ArgumentException("Visualization must be an object.");
        Visualization.Validate();
        if (LocalController is null) throw new ArgumentException("LocalController must be an object.");
        LocalController.Validate();
        AudioDeviceSelection.ValidateConfiguration(VirtualAudioDevices, AudioDeviceLatencyMilliseconds);
        AudioDeviceOptions.Validate(AudioDevices);
        if (ConfigurationVersion != ConfigurationSchema.CurrentVersion)
            throw new ArgumentException("ConfigurationVersion must match the supported schema version.");
        if (!double.IsFinite(RequestDeduplicationSeconds) || RequestDeduplicationSeconds is < 0 or > 3600)
            throw new ArgumentException("RequestDeduplicationSeconds must be between zero and 3600.");
        if (!double.IsFinite(PointHitDiameterPercent) || PointHitDiameterPercent is <= 0 or > 100)
            throw new ArgumentException("PointHitDiameterPercent must be greater than zero and at most 100.");
        if (DisplayScreens is null)
            throw new ArgumentException("DisplayScreens must be an object.");
        if (ControllerDefinitions is null || ControllerDefinitions.Count > 128) throw new ArgumentException("Invalid controller definitions cache.");
        foreach (var entry in ControllerDefinitions)
        {
            if (entry.Value is null || entry.Key != entry.Value.ControllerId) throw new ArgumentException("Controller cache identity mismatch.");
            entry.Value.Validate();
        }
        if (DisplayScreens.Values.Where(screens => screens is not null).Sum(screens => screens.Count(s => s?.IsVisualization == true)) > 1)
            throw new ArgumentException("Only one fullscreen visualization screen is supported per Experience instance.");
        if (DisplayScreens.Values.Sum(s => s?.Count(screen => screen?.IsCapture == true) ?? 0) > 1) throw new ArgumentException("Only one capture background is supported per Experience instance.");
        var homeAssistantScreens = DisplayScreens.Values.Sum(s => s?.Count(screen => screen?.IsHomeAssistant == true) ?? 0);
        if (homeAssistantScreens > 1) throw new ArgumentException("Only one Home Assistant background is supported per Experience instance.");
        if (homeAssistantScreens > 0 && HomeAssistant.DashboardUrl.Length == 0) throw new ArgumentException("Set HomeAssistant.DashboardUrl before adding its background.");
        var configuredDisplays = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var display in DisplayScreens)
        {
            if (display.Value?.Count(s => s?.IsBackgroundMask == true) > 1) throw new ArgumentException("Each display can have only one global background mask.");
            if (string.IsNullOrWhiteSpace(display.Key) || !configuredDisplays.Add(display.Key) || display.Value is null)
                throw new ArgumentException("DisplayScreens requires unique display names and nonnull arrays.");
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var screen in display.Value)
            {
                if (screen is null || string.IsNullOrWhiteSpace(screen.Id) || screen.Id.Length > 128 || !ids.Add(screen.Id) || !names.Add(screen.Name))
                    throw new ArgumentException("Screens require unique IDs and names within their display.");
                ScreenOptions.ValidateName(screen.Name);
                PhotoBooth.Networking.RoleList.Parse(screen.Roles);
                if (screen.MediaFile is not null)
                {
                    ScreenOptions.ValidateMediaFile(screen.MediaFile);
                    if (!screen.IsVideo) throw new ArgumentException("MediaFile bindings belong only to video/image screens.");
                }
                if (screen.DefaultName is not null) ScreenOptions.ValidateName(screen.DefaultName);
                if (screen.Type is not ("video" or "mat" or "visualization" or "capture" or "homeAssistant" or "fastled" or "background"))
                    throw new ArgumentException("Screen type must be video, mat, visualization, capture, homeAssistant, fastled or background.");
                if (screen.IsNegative && !screen.IsMat)
                    throw new ArgumentException("Only mat screens support IsNegative.");
                if (screen.Framing is null) throw new ArgumentException("Screen framing cannot be null.");
                screen.Framing.Validate();
                if (!screen.IsVideo && screen.Framing != new VideoFramingOptions())
                    throw new ArgumentException("Only video/image screens support zoom and pan.");
                if (!double.IsFinite(screen.Brightness) || screen.Brightness is < 0 or > 100)
                    throw new ArgumentException("Screen Brightness must be a percentage from 0 to 100.");
                if (screen.Points is null)
                    throw new ArgumentException("Each screen requires points.");
                if (screen.IsBackgroundMask && screen.Perspective is not null)
                    throw new ArgumentException("Background masks cannot have a source perspective.");
                screen.BlackKey?.Validate();
                screen.Perspective?.Validate();
                if (screen.IsLed != (screen.Perspective?.IsLed == true))
                    throw new ArgumentException("LED perspectives belong only to fastled screens; each LED screen needs a perspective.");
                screen.ValidatePoints(screen.Points);
            }
        }
        if (DisplayAliases is null)
            throw new ArgumentException("DisplayAliases must be an object.");
        var aliasNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var alias in DisplayAliases)
        {
            if (string.IsNullOrWhiteSpace(alias.Key) || string.IsNullOrWhiteSpace(alias.Value) ||
                alias.Key.Contains('/') || alias.Key.Contains(':') ||
                alias.Key.Trim().StartsWith(@"\\.\", StringComparison.Ordinal) || !aliasNames.Add(alias.Key.Trim()))
                throw new ArgumentException("Display aliases require unique, nonempty names and Windows display targets; names cannot contain slashes, colons or the Windows device prefix.");
        }
        DisplayBackground.Validate(DisplayBackgrounds, DisplayAliases, DisplayScreens.Keys.ToDictionary(name => name, _ => new PointOptions()));
        if (
            !double.IsFinite(TransitionInSeconds) || TransitionInSeconds is < 0 or > 3600 ||
            !double.IsFinite(TransitionOutSeconds) || TransitionOutSeconds is < 0 or > 3600 ||
            !double.IsFinite(AudioTransitionInSeconds) || AudioTransitionInSeconds is < 0 or > 3600 ||
            !double.IsFinite(AudioTransitionOutSeconds) || AudioTransitionOutSeconds is < 0 or > 3600 ||
            string.IsNullOrWhiteSpace(VideoDirectory) || string.IsNullOrWhiteSpace(AudioDirectory))
            throw new ArgumentException("Invalid Experience configuration.");
        MediaPath.ResolveDirectory(VideoDirectory);
        MediaPath.ResolveDirectory(AudioDirectory);
        if (Points is null)
            throw new ArgumentException("Points must be an object.");
        Points.Validate();
        if (BlackKey is null)
            throw new ArgumentException("BlackKey must be an object.");
        BlackKey.Validate();
    }

    public static ExperienceOptions Parse(string json)
    {
        var root = ConfigurationSchema.Read(json);
        var options = System.Text.Json.JsonSerializer.Deserialize<ExperienceOptions>(root.ToJsonString(),
            ConfigurationSchema.Json)!;
        options.Validate();
        return options;
    }
}
