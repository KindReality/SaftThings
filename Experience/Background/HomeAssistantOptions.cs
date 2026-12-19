namespace Experience;

public sealed record HomeAssistantOptions
{
    public string DashboardUrl { get; init; } = "";
    public string ExecutablePath { get; init; } = "";

    internal void Validate()
    {
        if (DashboardUrl is null || ExecutablePath is null) throw new ArgumentException("HomeAssistant requires a dashboard URL and browser path, which may be empty before setup.");
        if (DashboardUrl.Length == 0) return;
        if (DashboardUrl.Length > 2048 || DashboardUrl != DashboardUrl.Trim() || DashboardUrl.Any(char.IsControl) ||
            !Uri.TryCreate(DashboardUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0)
            throw new ArgumentException("HomeAssistant.DashboardUrl must be an HTTP or HTTPS URL without embedded credentials.");
    }
}
