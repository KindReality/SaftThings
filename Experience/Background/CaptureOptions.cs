namespace Experience;

public sealed record CaptureOptions
{
    // Empty prefers the only USB input, then the only video input. Otherwise choose a name explicitly.
    public string VideoDeviceName { get; init; } = "";
    public string AudioDeviceName { get; init; } = "";
    public bool Mute { get; init; } = true;
    public double Volume { get; init; } = 100;
    public string ExecutablePath { get; init; } = "";
    internal void Validate()
    {
        if (VideoDeviceName is null || AudioDeviceName is null || ExecutablePath is null ||
            VideoDeviceName.Length > 512 || AudioDeviceName.Length > 512 || !double.IsFinite(Volume) || Volume is < 0 or > 100)
            throw new ArgumentException("Capture requires valid input names, browser path, and Volume from 0 to 100.");
    }
}
