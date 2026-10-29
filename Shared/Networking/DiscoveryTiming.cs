namespace PhotoBooth.Networking;

internal static class DiscoveryTiming
{
    internal const int IntervalSeconds = 20;
    // Allow two missed announcements before considering a peer unavailable.
    internal const int PeerTimeoutMilliseconds = IntervalSeconds * 3 * 1000;
}
