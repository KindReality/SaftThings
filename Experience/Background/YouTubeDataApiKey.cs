using System.IO;

namespace Experience;

internal static class YouTubeDataApiKey
{
    private const string EnvironmentName = "SAFTTHINGS_YOUTUBE_API_KEY";

    internal static string? Read()
    {
        var configured = Environment.GetEnvironmentVariable(EnvironmentName);
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();

        // This machine-local directory is outside the published network share.
        // Its ACL grants read access to the Experience account.
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "SaftThings", "Secrets", "youtube-data-api.key");
        try
        {
            var key = File.ReadAllText(path).Trim();
            return key.Length > 0 ? key : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
