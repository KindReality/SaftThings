using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;

namespace Experience;

// Owns one dedicated background browser, never the user's normal browser windows.
internal sealed class BackgroundBrowser : IAsyncDisposable
{
    private readonly Process _process;
    private readonly BackgroundProcessJob _job;
    private readonly FileStream _profileLock;
    private readonly bool _startParked;
    private bool _disposed, _standby;
    private nint _placedWindow, _anchor;
    private TopmostGuard? _guard;
    internal int ProcessId => _process.Id;
    internal bool HasExited => _disposed || _process.HasExited;
    internal bool HasWindow => Window() != 0;
    internal bool IsHung { get { var window = Window(); return window != 0 && IsHungAppWindow(window); } }
    internal BackgroundBrowser(string executable, string profile, string url, params string[] extraArguments)
        : this(executable, profile, url, null, extraArguments) { }
    internal BackgroundBrowser(string executable, string profile, string url, Action<string>? prepareProfile, string[] extraArguments,
        bool startParked = false, bool browserWindow = false)
    {
        _startParked = startParked;
        Directory.CreateDirectory(profile);
        _profileLock = new(Path.Combine(profile, ".saft-player.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            prepareProfile?.Invoke(profile);
            _job = new();
            var start = new ProcessStartInfo(Executable(executable)) { UseShellExecute = false };
            foreach (var argument in new[] { "--user-data-dir=" + profile, "--no-first-run", "--no-default-browser-check", "--disable-background-mode", "--autoplay-policy=no-user-gesture-required",
                "--disable-backgrounding-occluded-windows", "--disable-features=CalculateNativeWinOcclusion" }.Concat(extraArguments))
                start.ArgumentList.Add(argument);
            if (startParked)
            {
                // Start only an empty page, then park the owned window before navigation.
                start.WindowStyle = ProcessWindowStyle.Minimized;
                start.ArgumentList.Add("--window-position=-32000,-32000");
                start.ArgumentList.Add("--window-size=320,240");
            }
            else start.ArgumentList.Add("--start-fullscreen");
            if (browserWindow)
            {
                start.ArgumentList.Add("--new-window");
                start.ArgumentList.Add(url);
            }
            else start.ArgumentList.Add("--app=" + url);
            _process = Process.Start(start) ?? throw new InvalidOperationException("The background browser did not start.");
            try { _job.Assign(_process); }
            catch { try { _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } _process.Dispose(); throw; }
        }
        catch { _job?.Dispose(); _profileLock.Dispose(); throw; }
    }
    internal static string Executable(string configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(configured));
            return File.Exists(path) ? path : throw new FileNotFoundException("Configured background browser is unavailable.", path);
        }
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            foreach (var relative in new[] { "Google/Chrome/Application/chrome.exe", "Microsoft/Edge/Application/msedge.exe" })
            {
                var path = Path.Combine(Environment.GetFolderPath(folder), relative.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(path)) return path;
            }
        throw new FileNotFoundException("Install Google Chrome or Microsoft Edge, or configure the background browser executable.");
    }
    internal void SetStandby(bool standby)
    {
        _standby = standby;
        var window = Window(); if (window != 0 && standby) ShowWindowAsync(window, 7);
    }
    internal bool Park(Rectangle? bounds = null)
    {
        var window = Window();
        if (window == 0) return false;
        // A fully transparent owned window remains unminimized for Chromium's
        // media and layout checks. The current visual remains visible underneath.
        var extended = GetWindowLongPtr(window, -20).ToInt64();
        SetWindowLongPtr(window, -20, (nint)(extended | 0x00080000L));
        SetLayeredWindowAttributes(window, 0, 0, 2);
        if (IsIconic(window))
        {
            ShowWindowAsync(window, 4);
            return false;
        }
        if (bounds is { } placement)
        {
            SetFrame(window, framed: false);
            SetWindowPos(window, new nint(1), placement.X, placement.Y, placement.Width, placement.Height, 0x4030);
        }
        return true;
    }
    private const long FrameStyle = 0x00C00000L | 0x00040000L | 0x00800000L;
    private long? _originalFrameStyle;

    private bool SetFrame(nint window, bool framed)
    {
        var style = GetWindowLongPtr(window, -16).ToInt64();
        _originalFrameStyle ??= style & FrameStyle;
        var next = (style & ~FrameStyle) | (framed ? _originalFrameStyle.Value : 0);
        if (style == next) return false;
        SetWindowLongPtr(window, -16, (nint)next);
        return true;
    }

    internal void SetFrame(bool framed)
    {
        var window = Window();
        if (window != 0 && SetFrame(window, framed))
            SetWindowPos(window, 0, 0, 0, 0, 0, 0x0237); // Frame changed; keep size, position, activation and z-order.
    }

    internal bool Place(Rectangle bounds, nint experience, bool framed = false)
    {
        if (_standby) return false;
        var window = Window(); if (window == 0) return false;
        SetFrame(window, framed);
        ShowWindowAsync(window, 4);
        var controllerEditing = PhotoBooth.Windows.ConfigurationShortcut.ControllerFocused &&
            !PhotoBooth.Windows.ConfigurationShortcut.ExperiencePresentsOn(window);
        var after = controllerEditing || ConfigurationDialog.Active ? experience : TopmostGuard.RaiseAfter(window, experience);
        var placed = SetWindowPos(window, after, bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x4030);
        if (!placed) return false;
        _anchor = experience;
        if (_placedWindow != window)
        {
            _guard?.Dispose();
            _placedWindow = window;
            _guard = new TopmostGuard(window, System.Windows.Threading.Dispatcher.CurrentDispatcher,
                () => !_standby && !_disposed, () => null, anchor: () => _anchor);
        }
        if (_startParked)
        {
            var extended = GetWindowLongPtr(window, -20).ToInt64();
            if ((extended & 0x00080000L) != 0)
            {
                SetLayeredWindowAttributes(window, 0, 255, 2);
                SetWindowLongPtr(window, -20, (nint)(extended & ~0x00080000L));
            }
        }
        return placed;
    }
    internal bool PresentationVisible(Rectangle bounds, bool requireFill = true)
    {
        var window = Window();
        if (_standby || window == 0 || IsIconic(window)) return false;
        _guard?.EnsureTopmost("ExternalPlayerVisibility");
        return (requireFill ? WindowFills(window, bounds) : WindowOnDisplay(window, bounds)) &&
            !PhotoBooth.Windows.ConfigurationShortcut.ControllerCovers(window, bounds);
    }

    internal bool WindowFills(Rectangle bounds)
    {
        var window = Window();
        return !_standby && window != 0 && !IsIconic(window) && WindowFills(window, bounds);
    }

    internal Rectangle? NativeWindowBounds()
    {
        var window = Window();
        return window != 0 && GetWindowRect(window, out var rect)
            ? Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom) : null;
    }

    internal bool AlignFullscreenWindow(Rectangle bounds)
    {
        var window = Window();
        return !_standby && window != 0 && !IsIconic(window) &&
            SetWindowPos(window, 0, bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x4034);
    }

    internal bool WindowOnDisplay(Rectangle bounds)
    {
        var window = Window();
        return !_standby && window != 0 && !IsIconic(window) && WindowOnDisplay(window, bounds);
    }

    private static bool WindowOnDisplay(nint window, Rectangle bounds) =>
        GetWindowRect(window, out var rect) && rect.Right > rect.Left && rect.Bottom > rect.Top &&
        bounds.Contains(rect.Left + (rect.Right - rect.Left) / 2, rect.Top + (rect.Bottom - rect.Top) / 2);

    private static bool WindowFills(nint window, Rectangle bounds) =>
        GetWindowRect(window, out var rect) &&
        Math.Abs((long)rect.Left - bounds.Left) <= 8 && Math.Abs((long)rect.Top - bounds.Top) <= 8 &&
        Math.Abs((long)rect.Right - bounds.Right) <= 8 && Math.Abs((long)rect.Bottom - bounds.Bottom) <= 8;

    internal bool Focus()
    {
        if (_standby) return false;
        var window = Window();
        if (window == 0) return false;
        if (IsIconic(window)) ShowWindowAsync(window, 9);
        _guard?.EnsureTopmost("InteractivePlayerFocus", force: true);
        SetForegroundWindow(window);
        return true;
    }
    private nint Window()
    {
        if (HasExited) return 0;
        nint result = 0;
        EnumWindows((window, _) => { GetWindowThreadProcessId(window, out var pid); if (pid == _process.Id && IsWindowVisible(window)) { result = window; return false; } return true; }, 0);
        return result;
    }
    internal Task WaitForExitAsync(CancellationToken token) => _process.WaitForExitAsync(token);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        var window = Window(); _disposed = true;
        _guard?.Dispose();
        if (window != 0) PostMessage(window, 0x10, 0, 0);
        try
        {
            if (!_process.HasExited)
                try { await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (TimeoutException)
                {
                    if (!_process.HasExited)
                    {
                        PhotoBooth.Diagnostics.Telemetry.Warning("OwnedBrowserForcedClose", new { ProcessId });
                        _process.Kill(entireProcessTree: true);
                        await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
                    }
                }
        }
        finally { _job.Dispose(); _process.Dispose(); _profileLock.Dispose(); }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    private delegate bool Callback(nint window, nint state);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out NativeRect bounds);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Callback callback, nint state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint window, uint message, nint w, nint l);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint window, uint colorKey, byte alpha, uint flags);
}
