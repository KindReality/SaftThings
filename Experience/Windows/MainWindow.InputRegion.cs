using System.Drawing;

namespace Experience;

public sealed partial class MainWindow
{
    private ExperienceOptions? _inputOptions;
    private (Size Window, Size Client, Point Offset, string? Selected, bool Blocked, int Revision, int Dpi) _inputKey;
    private int _inputRevision;
    private int _backgroundFadeGeneration;
    private readonly Dictionary<string,string?> _inputCaptions = new();
    private long _inputFlashUntil;
    private bool _updatingInputRegion, _backgroundCovered;
    private (Size Client, string Type, Size Hint) _inputHint;

    private bool HasVisibleMask => _options.ScreensFor(_display)
        .Any(screen => screen.IsMask && screen.Points.Enabled);

    internal void RefreshInputRegion()
    {
        if (!IsHandleCreated || IsDisposed || _updatingInputRegion || _options is null || _pointPreviews is null || _framing is null || _modifierFraming is null || ClientSize.Width < 2 || ClientSize.Height < 2) return;
        var selected = _calibration?.SelectedScreen;
        var selectedId = selected?.DisplayName == _display ? selected.ScreenId : null;
        var offset = PointToScreen(Point.Empty) - new Size(Left, Top);
        var transparent = DisplayBackground.For(_display, _options).A == 0 && !_backgroundCovered;
        var blocked = !transparent ||
            _mouseHeld || _framing.Dragging || _modifierFraming.Active || _nameEditor is not null || _submenu != ConfigurationSubmenu.None ||
            Environment.TickCount64 < _inputFlashUntil;
        var key = (Size, ClientSize, offset, selectedId, blocked, _inputRevision, DeviceDpi);
        if (ReferenceEquals(_inputOptions,_options) && _inputKey == key) return;
        _inputOptions = _options; _inputKey = key;
        _updatingInputRegion = true;
        try
        {
            Region? next = null;
            if (_options.ConfigurationMode && !blocked)
            {
                var definition = _options.ScreensFor(_display).FirstOrDefault(s => s.Id == selectedId);
                var type = definition?.IsLocked == true ? "locked" : definition?.IsVideo == true ? "video" : definition?.IsMat == true ? "mat" : null;
                var hint = System.Drawing.Size.Empty;
                if (type is not null)
                {
                    if (_inputHint.Client != ClientSize || _inputHint.Type != type) _inputHint = (ClientSize,type,ScreenActionHint.Measure(ClientSize.Width,ClientSize.Height,type));
                    hint = _inputHint.Hint;
                }
                using var client = ConfigurationInputRegion.Create(ClientSize,_options.ScreensFor(_display),_pointPreviews,selectedId,
                    _options.PointHitDiameterPercent,8*DeviceDpi/96f,s => _inputCaptions.GetValueOrDefault(s.Id),hint);
                client.Translate(offset.X,offset.Y);
                next = new Region(new Rectangle(Point.Empty,Size));
                next.Exclude(new Rectangle(offset,ClientSize)); next.Union(client);
            }
            var old = Region; Region = next; old?.Dispose();
            ApplyToolsInputRegion();
        }
        catch (Exception ex)
        {
            // Keep editing usable if Windows rejects an unusual transient outline.
            var old = Region; Region = null; old?.Dispose();
            PhotoBooth.Diagnostics.Telemetry.Warning("ConfigurationInputRegionFailed",new {DisplayName=_display,Reason=ex.Message});
        }
        finally { _updatingInputRegion=false; }
    }
    private void ApplyToolsInputRegion()
    {
        if (_ledTools is null || _ledTools.IsDisposed) return;
        var copy = Region?.Clone();
        var offset = PointToScreen(Point.Empty) - new Size(Left,Top);
        copy?.Translate(-offset.X,-offset.Y);
        var old = _ledTools.Region; _ledTools.Region=copy; old?.Dispose();
    }
    internal void FlashInputRegion()
    {
        _inputFlashUntil=Environment.TickCount64+400; RefreshInputRegion();
    }
    internal bool PointerOverTransparentBackground
    {
        get
        {
            if (!_options.ConfigurationMode || !Visible || !IsHandleCreated || Region is null) return false;
            var at=PointToClient(System.Windows.Forms.Cursor.Position);
            var offset=PointToScreen(Point.Empty)-new Size(Left,Top);
            return ClientRectangle.Contains(at) && !Region.IsVisible(at.X+offset.X,at.Y+offset.Y);
        }
    }
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); RefreshInputRegion(); }
    protected override void OnClientSizeChanged(EventArgs e) { base.OnClientSizeChanged(e); RefreshInputRegion(); }
}
