using System.Text.Json;
using System.Text.Json.Nodes;
using Controller.Configuration;
using Controller.Networking;
using PhotoBooth.Networking;
using static Controller.Windows.ShowEditorControls;

namespace Controller.Windows;

internal sealed class PlaylistCommandEditor : UserControl
{
    private const string DisplayTextKind = "Display text";
    private const string DefaultDisplay = "(Default display)";
    private readonly ComboBox _kind;
    private readonly ShowEditorFields _fields;
    private readonly bool _manual;
    private readonly ShowConfiguration _show;
    private readonly ControllerOptions _options;
    private readonly ExperiencePeer[] _peers;
    private readonly string[] _media;
    private readonly string[] _serialDevices;
    private readonly Action _changed;
    private PlaylistCommand _original;
    private string _loadedKind;
    private ComboBox? _device, _value, _target;
    private CheckBox? _loop, _mute;
    private NumericUpDown? _volume, _channel, _fadeDuration, _playbackSpeed, _textDuration;
    private TextBox? _raw, _event, _input, _message;
    private bool _loading;
    internal int ContentHeight => _fields.Height + 8;
    internal PlaylistCommandEditor(PlaylistCommand command, ShowConfiguration show, ControllerOptions options, ExperiencePeer[] peers, string[] media, Action changed, string[]? serialDevices = null, bool manual = false)
    {
        _manual = manual; _fields = new(manual ? 2 : 1, compact: manual);
        _show = show; _options = options; _peers = peers; _media = media; _changed = changed; _original = command;
        _serialDevices = options.Arduinos.Select(a => a.Name).Concat(serialDevices ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Dock = DockStyle.Top; AutoSize = false; Height = 480; BackColor = DarkTheme.Surface;
        _loadedKind = Kind(command);
        string[] kinds = ["Video", "Audio", "YouTube", "Pause YouTube", "Resume YouTube", "Stop YouTube", "Restart YouTube", "Fade in", "Fade out", "Background fade in", "Background fade out", "Scene command", "Local playlist", "Network playlist", "Event", DisplayTextKind, "Arduino", "Advanced JSON"];
        _kind = Choice(manual ? kinds.Where(k => IsEventKind(k) == IsEventKind(_loadedKind)) : kinds, _loadedKind);
        if (manual) { Dock = DockStyle.Fill; Controls.Add(ScrollContainer(_fields, compact: true)); }
        else { var layout = new ShowEditorFields(); layout.Field("Command type", _kind); layout.Wide(_fields); Controls.Add(layout); }
        Render();
        _kind.SelectedIndexChanged += (_, _) =>
        {
            if (_loading) return;
            // Changing types is deliberate. Advanced JSON starts from the current form when valid.
            if (_kind.Text == "Advanced JSON")
            {
                try { _original = ReadKind(_loadedKind); }
                catch (Exception) { _original = command; }
            }
            else _original = DefaultFor(_kind.Text);
            _loadedKind = _kind.Text; Render(); _changed();
        };
    }
    private static bool IsEventKind(string kind) => kind is "Event" or DisplayTextKind;
    private static string Kind(PlaylistCommand c)
    {
        if (c.Type == "event" && TextDisplayEvent.IsTextDisplay(c.Payload)) return DisplayTextKind;
        if (ControllerOptions.Same(ControllerOptions.Text(c.Payload, "experience"), "youtube")) return ControllerOptions.Text(c.Payload, "command")?.ToLowerInvariant() switch
        {
            "pause" => "Pause YouTube", "resume" => "Resume YouTube", "stop" => "Stop YouTube", "restart" => "Restart YouTube", null or "play" => "YouTube", _ => "Advanced JSON"
        };
        if (ControllerOptions.Same(ControllerOptions.Text(c.Payload, "experience"), "background") && VideoFadeCommand.IsFade(ControllerOptions.Text(c.Payload, "command")))
            return ControllerOptions.Same(ControllerOptions.Text(c.Payload, "command"), "fadeOut") ? "Background fade out" : "Background fade in";
        if (c.Playlist is not null) return "Local playlist";
        if (c.Transport == "arduino") return "Arduino";
        if (c.Type == "event") return "Event";
        if (ControllerOptions.Text(c.Payload, "command") is { } cmd) return !string.IsNullOrWhiteSpace(ControllerOptions.Text(c.Payload, "roles")) ? "Advanced JSON" :
            cmd.ToLowerInvariant() switch { "play" when ControllerOptions.Text(c.Payload, "experience") is "video" or "audio" => ControllerOptions.Text(c.Payload, "experience") == "video" ? "Video" : "Audio", "fadein" => "Fade in", "fadeout" => "Fade out", "scene" => "Scene command", "playlist" => "Network playlist", _ => "Advanced JSON" };
        var p = c.Payload;
        if (!string.IsNullOrWhiteSpace(ControllerOptions.Text(p, "roles"))) return "Advanced JSON";
        if (p.ValueKind == JsonValueKind.Object && p.EnumerateObject().Any(f => f.Name.Equals("audioDevices", StringComparison.OrdinalIgnoreCase))) return "Advanced JSON";
        return ControllerOptions.Text(p, "experience") is "video" ? "Video" : ControllerOptions.Text(p, "experience") is "audio" ? "Audio" : "Advanced JSON";
    }
    private PlaylistCommand DefaultFor(string kind) => kind switch
    {
        "Video" => Application.ShowEditSession.DefaultCommand(),
        "Audio" => new() { Device = "*", Payload = JsonSerializer.SerializeToElement(new { experience = "audio", value = "", audioDevice = "*", volume = 100 }) },
        "YouTube" => new() { Device = "*", Payload = JsonSerializer.SerializeToElement(new { experience = "youtube", command = "play", value = "", displayName = "*", loop = true, mute = false, volume = 20 }) },
        "Pause YouTube" or "Resume YouTube" or "Stop YouTube" or "Restart YouTube" => new() { Device = "*", Payload = JsonSerializer.SerializeToElement(new { experience = "youtube", command = kind.Split(' ')[0].ToLowerInvariant(), displayName = "*" }) },
        "Background fade in" or "Background fade out" => new() { Device = "*", Payload = JsonSerializer.SerializeToElement(new { experience = "background", command = kind.EndsWith("out", StringComparison.Ordinal) ? "fadeOut" : "fadeIn", displayName = "*", durationSeconds = 1 }) },
        "Fade in" or "Fade out" => new() { Device = "*", Payload = JsonSerializer.SerializeToElement(new { experience = "video", command = kind == "Fade in" ? "fadeIn" : "fadeOut", screen = "*", durationSeconds = 1 }) },
        "Local playlist" => new() { Playlist = _show.Playlists.FirstOrDefault(p => p.Type == "storyboard")?.Name ?? "" },
        "Scene command" => new() { Device = _options.EffectiveDeviceName, Payload = JsonSerializer.SerializeToElement(new { command = "scene", value = _show.Scenes.FirstOrDefault()?.Name ?? "" }) },
        "Network playlist" => new() { Device = _options.EffectiveDeviceName, Payload = JsonSerializer.SerializeToElement(new { command = "playlist", value = _show.Playlists.FirstOrDefault(p => p.Type == "storyboard")?.Name ?? "" }) },
        "Event" => new() { Type = "event", Device = "*", Payload = JsonSerializer.SerializeToElement(new { input = "motion", @event = "motion.detected" }) },
        DisplayTextKind => new() { Type = "event", Device = _options.EffectiveDeviceName, Payload = JsonSerializer.SerializeToElement(new
            { input = "text", @event = TextDisplayEvent.Name, value = "", durationSeconds = TextDisplayEvent.DefaultDurationSeconds }) },
        "Arduino" => new() { Transport = "arduino", Device = _serialDevices.FirstOrDefault() ?? "", Payload = JsonSerializer.SerializeToElement(new { command = "status" }) },
        _ => Application.ShowEditSession.DefaultCommand()
    };
    private JsonObject Payload() => _original.Payload.ValueKind == JsonValueKind.Object ? JsonNode.Parse(_original.Payload.GetRawText(), new() { PropertyNameCaseInsensitive = true })!.AsObject() : new();
    private void Render()
    {
        _loading = true;
        if (_manual) _kind.Parent?.Controls.Remove(_kind);
        foreach (Control c in _fields.Controls.Cast<Control>().ToArray()) c.Dispose();
        _fields.Controls.Clear(); _fields.RowStyles.Clear(); _fields.RowCount = 0;
        _device = _value = _target = null; _loop = _mute = null; _volume = _channel = _fadeDuration = _playbackSpeed = _textDuration = null; _raw = _event = _input = _message = null;
        string T(string name, string fallback = "") => ControllerOptions.Text(_original.Payload, name) ?? fallback;
        JsonNode? Node(string name) => Payload()[name];
        void Field(string label, Control c) { _fields.Field(label, c); Watch(c, () => { if (!_loading) _changed(); }); }
        if (_manual) _fields.Field(IsEventKind(_loadedKind) ? "Event type" : "Command type", _kind);
        if (_loadedKind == "Advanced JSON")
        {
            _raw = TextField(JsonSerializer.Serialize(_original, ControllerOptions.Json), true); _raw.Font = new("Consolas", 9); _raw.Height = 240;
            Field("Command JSON", _raw); _fields.Wide(Note("Complete command object: Transport, Type, Device, Payload, or a local Playlist reference. Existing custom fields are preserved."));
        }
        else if (_loadedKind == "Local playlist")
        { _value = Choice(_show.Playlists.Where(p => p.Type == "storyboard").Select(p => p.Name), _original.Playlist); Field("Storyboard", _value); }
        else
        {
            var devices = new[] { "*", _options.EffectiveDeviceName }.Concat(_peers.Select(p => p.Inventory.DeviceName));
            if (_loadedKind == "Arduino") devices = _serialDevices;
            _device = Choice(devices, _original.Device ?? "*", true); Field("Destination device", _device);
            if (_loadedKind is "YouTube" or "Pause YouTube" or "Resume YouTube" or "Stop YouTube" or "Restart YouTube" or "Background fade in" or "Background fade out")
            {
                _target = Choice(new[] { "*" }.Concat(_peers.SelectMany(p => p.Inventory.Screens.Select(s => s.Display))).Distinct(StringComparer.OrdinalIgnoreCase), T("displayName", "*"), true);
                Field("Display", _target);
                if (_loadedKind == "YouTube")
                {
                    _value = Choice([], T("value"), true); Field("YouTube URL or video ID", _value);
                    _loop = Check("Loop video", Node("loop")?.GetValue<bool>() == true); _mute = Check("Mute", Node("mute")?.GetValue<bool>() == true);
                    Watch(_mute, _changed); Watch(_loop, _changed);
                    _fields.Field("Playback", Toolbar(_mute, _loop));
                    _volume = Number(0, 100); _volume.Value = Math.Clamp(Node("volume")?.GetValue<decimal>() ?? 20, 0, 100); Field("Volume (%)", _volume);
                    _fields.Wide(Note("Fades the background to black, starts YouTube, then reveals it when playback is ready. Foreground screens stay visible."));
                }
                else if (_loadedKind.StartsWith("Background", StringComparison.Ordinal))
                {
                    _fadeDuration = Number(0, 86400); _fadeDuration.DecimalPlaces = 3;
                    _fadeDuration.Value = Math.Clamp(Node("durationSeconds")?.GetValue<decimal>() ?? 1, 0, 86400); Field("Fade duration (seconds)", _fadeDuration);
                    _fields.Wide(Note("Fade out covers the background with black. Fade in makes that layer transparent. Video and mat screens above it are unaffected."));
                }
                else _fields.Wide(Note(_loadedKind switch {
                    "Pause YouTube" => "Pauses the current video at its position. The paused picture remains visible.",
                    "Resume YouTube" => "Continues the paused video from its current position.",
                    "Restart YouTube" => "Starts the current video from the beginning, or reopens the last video after stopping.",
                    _ => "Stops the owned YouTube background and reveals the previous background source." }));
            }
            else if (_loadedKind is "Fade in" or "Fade out")
            {
                _target = Choice(new[] { "*" }.Concat(_peers.SelectMany(p => p.Inventory.Screens.Where(s => s.Kind == "video").Select(s => s.Display + "/" + s.Name))), T("screen", "*"), true);
                Field("Screen", _target);
                _fadeDuration = Number(0, 86400); _fadeDuration.DecimalPlaces = 3; _fadeDuration.Increment = .1m;
                _fadeDuration.Value = Math.Clamp(Node("durationSeconds")?.GetValue<decimal>() ?? 1, 0, 86400); Field("Fade duration (seconds)", _fadeDuration);
                _fields.Wide(Note("Fade out reveals the background or lower layers. Fade in restores visibility. Playback continues; item roles can target groups."));
            }
            else if (_loadedKind is "Video" or "Audio")
            {
                var audio = _loadedKind == "Audio";
                var extensions = audio ? Application.LivePlayback.Audio : Application.LivePlayback.Videos;
                _value = Choice(_media.Where(f => extensions.Contains(Path.GetExtension(f))), T("value"), true); Field("Media file", _value);
                var targets = new[] { "*" }.Concat(audio ? _peers.SelectMany(p => p.Inventory.Speakers.Select(s => s.Name)) : _peers.SelectMany(p => p.Inventory.Screens.Where(s => s.Kind == "video").Select(s => s.Display + "/" + s.Name)));
                _target = Choice(targets, T(audio ? "audioDevice" : "screen", "*"), true); Field(audio ? "Audio output" : "Screen", _target);
                _volume = Number(Node("volume")?.GetValue<decimal>() ?? 100, 100); Field("Volume (%)", _volume);
                _mute = Check("Mute", Node("mute")?.GetValue<bool>() ?? false); Watch(_mute, _changed);
                if (!audio)
                {
                    _loop = Check("Loop video", Node("loop")?.GetValue<bool>() ?? false); Watch(_loop, _changed);
                    _playbackSpeed = Number(1, 2); _playbackSpeed.Minimum = .5m; _playbackSpeed.DecimalPlaces = 2; _playbackSpeed.Increment = .1m;
                    _playbackSpeed.Value = (decimal)VideoPlaybackSpeed.Read(_original.Payload); _playbackSpeed.Width = 66; _playbackSpeed.AccessibleName = "Playback speed";
                    if (_manual) Watch(_playbackSpeed, _changed); else Field("Playback speed", _playbackSpeed);
                }
                if (_manual)
                {
                    var playback = new FlowLayoutPanel { Height = 32, WrapContents = false };
                    playback.Controls.Add(_mute); if (_loop is not null) playback.Controls.Add(_loop);
                    if (_playbackSpeed is not null) { playback.Controls.Add(new Label { Text = "Speed ×", AutoSize = true, Padding = new(0, 5, 0, 0) }); playback.Controls.Add(_playbackSpeed); }
                    _fields.Field("Playback", playback);
                }
                else { _fields.Wide(_mute); if (_loop is not null) _fields.Wide(_loop); }
                if (audio) { _channel = Number(Node("channel")?.GetValue<int>() ?? 0, 128); Field("Channel (0 = original)", _channel); }
                if (!_manual) _fields.Wide(Note("Item roles override direct outputs. Paths are relative to the local media library. Advanced JSON supports coordinated audioDevices arrays and other parameters."));
            }
            else if (_loadedKind is "Scene command" or "Network playlist")
            { _value = Choice(_loadedKind == "Scene command" ? _show.Scenes.Select(s => s.Name) : _show.Playlists.Where(p => p.Type == "storyboard").Select(p => p.Name), T("value"), true); Field(_loadedKind == "Scene command" ? "Scene" : "Playlist", _value); }
            else if (_loadedKind == DisplayTextKind)
            {
                var displays = new[] { DefaultDisplay, "*" }.Concat(_peers.SelectMany(p => p.Inventory.Screens
                    .SelectMany(s => new[] { s.DisplayLabel, s.Display }).Where(d => !string.IsNullOrWhiteSpace(d))));
                _target = Choice(displays, T("displayName", DefaultDisplay), true);
                Field("Display", _target);
                _textDuration = Number(Node("durationSeconds")?.GetValue<decimal>() ?? TextDisplayEvent.DefaultDurationSeconds,
                    TextDisplayEvent.MaximumDurationSeconds);
                _textDuration.Minimum = 1;
                _textDuration.DecimalPlaces = 3;
                Field("Duration (seconds)", _textDuration);
                _message = TextField(T("value").ReplaceLineEndings("\r\n"), multiline: true);
                _message.MaxLength = TextDisplayEvent.MaximumTextLength + 7; // Windows represents each of the seven allowed line breaks with CRLF.
                _message.Height = _manual ? 58 : 88;
                Field("Display message", _message);
            }
            else if (_loadedKind == "Event")
            { _input = TextField(T("input")); _event = TextField(T("event")); Field("Input", _input); Field("Event name", _event); }
            else
            { _raw = TextField(_original.Payload.GetRawText(), true); _raw.Font = new("Consolas", 9); Field("Arduino payload JSON", _raw); }
        }
        _loading = false;
    }
    internal PlaylistCommand Read() => ReadKind(_loadedKind);
    private PlaylistCommand ReadKind(string kind)
    {
        if (kind == "Advanced JSON") return JsonSerializer.Deserialize<PlaylistCommand>(_raw!.Text, ControllerOptions.Json) ?? throw new ArgumentException("Missing command JSON.");
        if (kind == "Local playlist") return new() { Playlist = _value!.Text };
        var body = Payload();
        if (kind is "YouTube" or "Pause YouTube" or "Resume YouTube" or "Stop YouTube" or "Restart YouTube")
        {
            body["experience"] = "youtube"; body["command"] = kind == "YouTube" ? "play" : kind.Split(' ')[0].ToLowerInvariant(); body["displayName"] = _target!.Text.Trim();
            if (kind == "YouTube") { body["value"] = _value!.Text.Trim(); body["loop"] = _loop!.Checked; body["mute"] = _mute!.Checked; body["volume"] = _volume!.Value; }
            YouTubeCommand.Validate(JsonSerializer.SerializeToElement(body));
        }
        else if (kind is "Background fade in" or "Background fade out")
        {
            body["experience"] = "background"; body["command"] = kind.EndsWith("out", StringComparison.Ordinal) ? "fadeOut" : "fadeIn";
            body["displayName"] = _target!.Text.Trim(); body["durationSeconds"] = _fadeDuration!.Value;
            BackgroundFadeCommand.Validate(JsonSerializer.SerializeToElement(body));
        }
        else if (kind is "Fade in" or "Fade out")
        {
            body["experience"] = "video"; body["command"] = kind == "Fade in" ? "fadeIn" : "fadeOut";
            body["screen"] = _target!.Text.Trim(); body["durationSeconds"] = _fadeDuration!.Value;
            VideoFadeCommand.Validate(JsonSerializer.SerializeToElement(body));
        }
        else if (kind is "Video" or "Audio")
        {
            var file = _value!.Text.Trim(); PhotoBooth.Media.MediaLibrary.Normalize(file);
            body["value"] = file; body[kind == "Audio" ? "audioDevice" : "screen"] = _target!.Text.Trim();
            body["mute"] = _mute!.Checked; body["volume"] = _volume!.Value;
            if (kind == "Video") { body["loop"] = _loop!.Checked; body["playbackSpeed"] = _playbackSpeed!.Value; }
            else { if (_channel!.Value > 0) body["channel"] = (int)_channel.Value; else body.Remove("channel"); }
        }
        else if (kind is "Scene command" or "Network playlist") body["value"] = _value!.Text.Trim();
        else if (kind == DisplayTextKind)
        {
            body["input"] = "text";
            body["event"] = TextDisplayEvent.Name;
            body["value"] = _message!.Text;
            body["durationSeconds"] = _textDuration!.Value;
            var display = _target!.Text.Trim();
            if (display.Length == 0 || ControllerOptions.Same(display, DefaultDisplay)) body.Remove("displayName");
            else body["displayName"] = display;
            body["value"] = TextDisplayEvent.Parse(JsonSerializer.SerializeToElement(body)).Value;
        }
        else if (kind == "Event") { body["input"] = _input!.Text.Trim(); body["event"] = _event!.Text.Trim(); }
        else body = JsonNode.Parse(_raw!.Text) as JsonObject ?? throw new ArgumentException("Arduino payload must be a JSON object.");
        return _original with { Device = _device!.Text.Trim(), Payload = JsonSerializer.SerializeToElement(body) };
    }
}
