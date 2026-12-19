namespace Experience;

public sealed record YouTubeOptions
{
    public string ExecutablePath { get; init; } = "";
    public string BrowserProfileDirectory { get; init; } = "";
    public string AmbientPlaylistId { get; init; } = "";
    public double ReadyTimeoutSeconds { get; init; } = 30;
    internal void Validate()
    {
        if (AmbientPlaylistId is null || (AmbientPlaylistId.Length != 0 &&
            !System.Text.RegularExpressions.Regex.IsMatch(AmbientPlaylistId, @"\A[A-Za-z0-9_-]{12,128}\z")))
            throw new ArgumentException("AmbientPlaylistId must be a YouTube playlist ID.");
        if (ExecutablePath is null || BrowserProfileDirectory is null || !double.IsFinite(ReadyTimeoutSeconds) || ReadyTimeoutSeconds is < 1 or > 300)
            throw new ArgumentException("YouTube requires valid browser paths and ReadyTimeoutSeconds from 1 to 300.");
    }
}
