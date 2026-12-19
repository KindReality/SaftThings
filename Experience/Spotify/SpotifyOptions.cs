namespace Experience;

public sealed record SpotifyOptions
{
    public bool Enabled { get; init; } = true;
    public bool StartMinimized { get; init; } = true;
    public bool ShowWindowFirst { get; init; }
    public string ExecutablePath { get; init; } = "";
    public double PollIntervalSeconds { get; init; } = 15;

    internal void Validate()
    {
        if (ExecutablePath is null || !double.IsFinite(PollIntervalSeconds) || PollIntervalSeconds is < 5 or > 3600)
            throw new ArgumentException("Spotify requires a valid ExecutablePath and PollIntervalSeconds from 5 to 3600.");
    }
}
