using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Media.Control;

namespace Experience;

internal interface ISpotifyApplication
{
    int[] ProcessIds();
    void StartMinimized(SpotifyOptions options);
}

internal sealed record SpotifyLocalTrack(string Title, string Artist);

internal sealed class SpotifyApplication : ISpotifyApplication
{
    public int[] ProcessIds()
    {
        using var current = Process.GetCurrentProcess();
        var session = current.SessionId;
        var ids = new List<int>();
        foreach (var process in Process.GetProcessesByName("Spotify"))
        {
            using (process)
            {
                try { if (process.SessionId == session && !process.HasExited) ids.Add(process.Id); }
                catch (InvalidOperationException) { /* A short-lived Spotify helper exited during enumeration. */ }
            }
        }
        return ids.Order().ToArray();
    }

    public void StartMinimized(SpotifyOptions options) => Start(options, ProcessWindowStyle.Minimized);

    internal static void OpenPlaylist(string? id)
    {
        if (id is null || !System.Text.RegularExpressions.Regex.IsMatch(id, @"\A[a-zA-Z0-9]{22}\z"))
            throw new ArgumentException("Invalid Spotify playlist ID.");
        using var process = Process.Start(new ProcessStartInfo("spotify:playlist:" + id) { UseShellExecute = true });
    }

    internal static async Task SendTransportAsync(string action, CancellationToken token)
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(token);
        var session = manager.GetSessions().FirstOrDefault(IsSpotifySession);
        if (session is null) throw new InvalidOperationException("Windows has no active Spotify playback session. Open Spotify and start a track first.");
        var applied = action switch
        {
            "play" => await session.TryPlayAsync().AsTask(token),
            "pause" => await session.TryPauseAsync().AsTask(token),
            "next" => await session.TrySkipNextAsync().AsTask(token),
            "previous" => await session.TrySkipPreviousAsync().AsTask(token),
            _ => throw new ArgumentException("Unsupported Spotify playback key.")
        };
        if (!applied) throw new InvalidOperationException("Spotify did not accept that playback command.");
    }

    // Reads the Windows session's current media. Retain paused tracks, preferring
    // a playing session when available. Broker failures propagate to the caller.
    internal static Task<SpotifyLocalTrack?> ReadCurrentTrackAsync(CancellationToken token) => ReadTrackAsync(true, token);

    internal static Task<SpotifyLocalTrack?> ReadPlayingTrackAsync(CancellationToken token) => ReadTrackAsync(false, token);

    internal static async Task<bool> IsPlayingAsync(CancellationToken token)
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(token);
        return manager.GetSessions().Any(session => IsSpotifySession(session) &&
            session.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing);
    }

    private static async Task<SpotifyLocalTrack?> ReadTrackAsync(bool includePaused, CancellationToken token)
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(token).ConfigureAwait(false);
        SpotifyLocalTrack? paused = null;
        foreach (var session in manager.GetSessions().Where(IsSpotifySession))
        {
            token.ThrowIfCancellationRequested();
            var status = session.GetPlaybackInfo().PlaybackStatus;
            if (status != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing &&
                (!includePaused || status != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused))
                continue;

            var media = await session.TryGetMediaPropertiesAsync().AsTask(token).ConfigureAwait(false);
            var title = NormalizeMediaLabel(media?.Title);
            if (title.Length == 0) continue;

            var track = new SpotifyLocalTrack(title, NormalizeMediaLabel(media?.Artist));
            status = session.GetPlaybackInfo().PlaybackStatus;
            if (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) return track;
            if (includePaused && status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused) paused ??= track;
        }
        return paused;
    }

    private static bool IsSpotifySession(GlobalSystemMediaTransportControlsSession session) =>
        session.SourceAppUserModelId.StartsWith("SpotifyAB.SpotifyMusic_", StringComparison.OrdinalIgnoreCase) ||
        session.SourceAppUserModelId.Equals("Spotify.exe", StringComparison.OrdinalIgnoreCase) ||
        session.SourceAppUserModelId.Equals("Spotify", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeMediaLabel(string? label) =>
        string.Join(' ', (label ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    internal async Task<nint> OpenWindowAsync(SpotifyOptions options, Rectangle bounds, CancellationToken token, bool show = true)
    {
        var window = FindWindow();
        if (window == 0)
        {
            Start(options, show ? ProcessWindowStyle.Normal : ProcessWindowStyle.Minimized);
            var started = Stopwatch.GetTimestamp();
            while ((window = FindWindow()) == 0)
            {
                if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(8))
                    throw new InvalidOperationException("Spotify did not open a desktop window.");
                await Task.Delay(100, token);
            }
        }

        if (!show)
        {
            MinimizeWindow(window);
            return window;
        }
        ShowWindowAsync(window, 9); // SW_RESTORE also makes minimized windows visible.
        if (!SetWindowPos(window, 0, bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x4040))
            throw new InvalidOperationException("Spotify opened, but its window could not be moved to the Theater display.");
        var placement = Stopwatch.GetTimestamp();
        while (!WindowReady(window) || System.Windows.Forms.Screen.FromHandle(window).Bounds != bounds)
        {
            if (Stopwatch.GetElapsedTime(placement) >= TimeSpan.FromSeconds(3))
                throw new InvalidOperationException("Spotify's window did not appear on the Theater display.");
            await Task.Delay(50, token);
        }
        SetForegroundWindow(window);
        return window;
    }

    internal static bool WindowReady(nint window) => IsPlayerWindow(window) && IsWindowVisible(window) && !IsIconic(window);
    internal string? VisibleDisplay()
    {
        var window = FindWindow();
        return WindowReady(window) ? System.Windows.Forms.Screen.FromHandle(window).DeviceName : null;
    }
    internal static void MinimizeWindow(nint window)
    {
        if (WindowReady(window)) ShowWindowAsync(window, 6);
    }

    internal static void ReloadWindow(nint window)
    {
        if (!WindowReady(window) || GetForegroundWindow() != window)
            throw new InvalidOperationException("Spotify must be in the foreground to reload its interface.");
        System.Windows.Forms.SendKeys.SendWait("^+r");
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();

    private static bool IsPlayerWindow(nint window)
    {
        if (window == 0 || IsHungAppWindow(window)) return false;
        var name = new StringBuilder(64);
        return GetClassName(window, name, name.Capacity) > 0 && name.ToString() is not ("#32770" or "Ghost");
    }

    private nint FindWindow()
    {
        foreach (var id in ProcessIds())
        {
            try
            {
                using var process = Process.GetProcessById(id);
                var window = process.MainWindowHandle;
                if (IsPlayerWindow(window)) return window;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { }
        }
        return 0;
    }

    private static void Start(SpotifyOptions options, ProcessWindowStyle style)
    {
        string target;
        if (!string.IsNullOrWhiteSpace(options.ExecutablePath))
        {
            target = Path.GetFullPath(Environment.ExpandEnvironmentVariables(options.ExecutablePath));
            if (!File.Exists(target)) throw new FileNotFoundException("Configured Spotify executable is unavailable.");
        }
        else
        {
            var classic = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Spotify", "Spotify.exe");
            // The registered protocol also supports the Microsoft Store edition.
            target = File.Exists(classic) ? classic : "spotify:";
        }
        using var process = Process.Start(new ProcessStartInfo(target)
        {
            UseShellExecute = true,
            WindowStyle = style
        });
        // Spotify is the user's shared application. Do not put it in a kill-on-close
        // job or close an existing instance when Experience exits.
    }

    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder name, int length);
}
