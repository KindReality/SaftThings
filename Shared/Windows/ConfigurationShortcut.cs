using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace PhotoBooth.Windows;

// One shortcut owner, with a hidden top-level receiver in each application. No network/service.
internal sealed class ConfigurationShortcut : Forms.NativeWindow, IDisposable
{
    private const int HotkeyId = 0x5343;
    private readonly uint _enable = RegisterWindowMessage("HomeTechnologies.EnableConfiguration.v1");
    private readonly uint _focus = RegisterWindowMessage("HomeTechnologies.FocusApplication.v1");
    private readonly uint _close = RegisterWindowMessage("HomeTechnologies.CloseApplication.v1");
    private readonly uint _standby = RegisterWindowMessage("HomeTechnologies.Standby.v1");
    private readonly uint _minimize = RegisterWindowMessage("HomeTechnologies.MinimizeApplication.v1");
    private readonly uint _restoreTogether = RegisterWindowMessage("HomeTechnologies.RestoreApplications.v1");
    private const string ControllerReceiver = "HomeTechnologies.Configuration.Controller";
    private const string ExperienceReceiver = "HomeTechnologies.Configuration.Experience";
    private const string LiveProperty = "HomeTechnologies.LiveSession";
    private const string StandbyProperty = "HomeTechnologies.Standby";
    private const string MinimizedTogetherProperty = "HomeTechnologies.MinimizedTogether";
    private readonly Action<bool>? _standbyReceived;
    private readonly Func<bool> _configured;
    private readonly Action<bool>? _stateReceived;
    private readonly Action? _focusReceived;
    private readonly Action? _closeReceived;
    private readonly Action? _minimizeReceived;
    private readonly Action? _restoreTogetherReceived;
    private readonly Forms.Timer _retry = new() { Interval = 1000 };
    private bool _registered, _disposed;
    internal bool OwnsShortcut => _registered && !_disposed;
    public ConfigurationShortcut(string application, Func<bool> configured, Action<bool> received, Action focus, Action? close = null, Action<bool>? standby = null, Action? minimize = null, Action? restoreTogether = null)
    {
        _configured = configured; _stateReceived = received; _focusReceived = focus; _closeReceived = close; _standbyReceived = standby; _minimizeReceived = minimize;
        _restoreTogetherReceived = restoreTogether;
        CreateHandle(new Forms.CreateParams { Caption = "HomeTechnologies.Configuration." + application });
        _retry.Tick += (_, _) => TryRegister();
        TryRegister(); _retry.Start();
    }
    public void ToggleBoth() => SetBoth(!_configured());
    public void SetBoth(bool enabled)
    {
        if (enabled && Grant("Experience") == 0) Grant("Controller");
        PostMessage(new nint(0xffff), _enable, enabled ? 1 : 2, 0);
    }
    private static nint Grant(string application)
    {
        var target = FindWindow(null, "HomeTechnologies.Configuration." + application);
        if (target != 0) { GetWindowThreadProcessId(target, out var pid); AllowSetForegroundWindow(pid); }
        return target;
    }
    public bool SwitchTo(string application)
    {
        var target = Grant(application);
        return target != 0 && PostMessage(target, _focus, 0, 0);
    }
    public void SetStandby(bool standby, bool minimizedTogether = false)
    {
        if (minimizedTogether) SetProp(Handle, MinimizedTogetherProperty, 1); else RemoveProp(Handle, MinimizedTogetherProperty);
        if (standby) SetProp(Handle, StandbyProperty, 1); else RemoveProp(Handle, StandbyProperty);
        NotifyExperienceStandby(standby);
    }
    internal void SetLiveSessionActive(bool active)
    {
        if (active) SetProp(Handle, LiveProperty, 1);
        else RemoveProp(Handle, LiveProperty);
    }

    internal static bool LiveSessionActive => GetProp(FindWindow(null, ExperienceReceiver), LiveProperty) != 0;

    internal static nint PresentationMonitor(nint window) => MonitorFromWindow(window, 2); // MONITOR_DEFAULTTONEAREST

    internal static void SetPresentationClaim(nint monitor, bool claimed)
    {
        var experience = FindWindow(null, ExperienceReceiver);
        if (experience == 0 || monitor == 0) return;
        var property = PresentationProperty(monitor);
        if (claimed) SetProp(experience, property, 1);
        else RemoveProp(experience, property);
    }

    internal static bool ExperiencePresentsOn(nint window)
    {
        var experience = FindWindow(null, ExperienceReceiver);
        return experience != 0 && GetProp(experience, PresentationProperty(PresentationMonitor(window))) != 0;
    }

    private static string PresentationProperty(nint monitor) => $"HomeTechnologies.Presentation.{monitor:X}";

    internal static bool ControllerCovers(nint window, System.Drawing.Rectangle bounds)
    {
        var receiver = FindWindow(null, ControllerReceiver);
        if (receiver == 0) return false;
        GetWindowThreadProcessId(receiver, out var controller);
        var above = GetWindow(window, 3); // GW_HWNDPREV
        for (var count = 0; above != 0 && count < 4096; count++, above = GetWindow(above, 3))
        {
            GetWindowThreadProcessId(above, out var owner);
            if (owner == controller && IsWindowVisible(above) && !IsIconic(above) && GetWindowRect(above, out var rect) &&
                bounds.IntersectsWith(System.Drawing.Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom)))
                return true;
        }
        return false;
    }

    public static bool ControllerInStandby => GetProp(FindWindow(null, ControllerReceiver), StandbyProperty) != 0;
    public static bool ControllerMinimizedTogether => GetProp(FindWindow(null, "HomeTechnologies.Configuration.Controller"), MinimizedTogetherProperty) != 0;
    public static void NotifyExperienceStandby(bool standby)
    {
        var target = FindWindow(null, "HomeTechnologies.Configuration.Experience");
        if (target != 0) PostMessage(target, RegisterWindowMessage("HomeTechnologies.Standby.v1"), standby ? 1 : 0, 0);
    }
    public static bool RequestClose(string application)
    {
        var target = FindWindow(null, "HomeTechnologies.Configuration." + application);
        return target != 0 && PostMessage(target, RegisterWindowMessage("HomeTechnologies.CloseApplication.v1"), 0, 0);
    }
    public static bool RequestMinimize(string application)
    {
        var target = FindWindow(null, "HomeTechnologies.Configuration." + application);
        return target != 0 && PostMessage(target, RegisterWindowMessage("HomeTechnologies.MinimizeApplication.v1"), 0, 0);
    }
    public static bool RequestRestoreTogether()
    {
        var target = FindWindow(null, "HomeTechnologies.Configuration.Controller");
        return target != 0 && PostMessage(target, RegisterWindowMessage("HomeTechnologies.RestoreApplications.v1"), 0, 0);
    }
    private void TryRegister() { if (!_disposed && !_registered) _registered = RegisterHotKey(Handle, HotkeyId, 0x4006, 0x43); }
    public static bool ControllerRunning => FindWindow(null, "HomeTechnologies.Configuration.Controller") != 0;
    public static bool ExperienceRunning => FindWindow(null, "HomeTechnologies.Configuration.Experience") != 0;
    public static bool ControllerFocused
    {
        get
        {
            var controller = FindWindow(null, "HomeTechnologies.Configuration.Controller");
            if (controller == 0) return false;
            GetWindowThreadProcessId(controller, out var c);
            GetWindowThreadProcessId(GetForegroundWindow(), out var f);
            return c != 0 && c == f;
        }
    }
    public static bool ApplicationFocused
    {
        get { GetWindowThreadProcessId(GetForegroundWindow(), out var pid); return pid == Environment.ProcessId; }
    }
    public static uint ForegroundProcessId { get { GetWindowThreadProcessId(GetForegroundWindow(),out var pid);return pid; } }
    protected override void WndProc(ref Forms.Message m)
    {
        if (!_disposed && m.Msg == 0x312 && m.WParam == HotkeyId)
        {
            var chord=m.LParam.ToInt64();
            if (_registered && (chord & 0xffff)==6 && ((chord>>16)&0xffff)==0x43) ToggleBoth();
            return;
        }
        if (!_disposed && (uint)m.Msg == _enable) { _stateReceived?.Invoke(m.WParam != 2); return; }
        if (!_disposed && (uint)m.Msg == _focus) { _focusReceived?.Invoke(); return; }
        if (!_disposed && (uint)m.Msg == _close) { _closeReceived?.Invoke(); return; }
        if (!_disposed && (uint)m.Msg == _standby) { _standbyReceived?.Invoke(m.WParam != 0); return; }
        if (!_disposed && (uint)m.Msg == _minimize) { _minimizeReceived?.Invoke(); return; }
        if (!_disposed && (uint)m.Msg == _restoreTogether) { _restoreTogetherReceived?.Invoke(); return; }
        base.WndProc(ref m);
    }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        _retry.Stop(); _retry.Dispose();
        RemoveProp(Handle, StandbyProperty);
        RemoveProp(Handle, LiveProperty);
        RemoveProp(Handle, MinimizedTogetherProperty);
        if (_registered) UnregisterHotKey(Handle, HotkeyId);
        DestroyHandle();
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out NativeRect bounds);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(nint h, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint h, int id);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint h, uint msg, nint w, nint l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string? c, string name);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint h, out uint process);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetProp(nint window, string name, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint GetProp(nint window, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint RemoveProp(nint window, string name);
}
