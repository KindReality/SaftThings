namespace Experience;

public sealed record YouTubeOptions
{
    public string ExecutablePath { get; init; } = "";
    public string BrowserProfileDirectory { get; init; } = "";
    public double ReadyTimeoutSeconds { get; init; } = 30;
    internal void Validate()
    {
        if (ExecutablePath is null || BrowserProfileDirectory is null || !double.IsFinite(ReadyTimeoutSeconds) || ReadyTimeoutSeconds is < 1 or > 300)
            throw new ArgumentException("YouTube requires valid browser paths and ReadyTimeoutSeconds from 1 to 300.");
    }
}
