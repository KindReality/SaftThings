using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Text;
using PhotoBooth.Networking;

namespace Experience;

// AVR-3805 protocol v4: CR-terminated ASCII, 9600 baud, 8N1.
internal sealed record DenonState(bool Power, decimal? VolumeDb, bool? Muted, string? SoundMode = null) : ExternalDeviceState;

internal sealed class DenonReceiver(string port, Func<string, CancellationToken, string>? exchange = null) : IExternalDeviceDriver
{
    private const string Stereo = "MSSTEREO";
    private const string FiveChannelStereo = "MS5CH STEREO";
    private const int RampIntervalMilliseconds = 150;
    private const int MaximumRampSteps = 40;
    private SerialPort? _serial;

    public ExternalDeviceState Start(CancellationToken token)
    {
        if (exchange is null)
        {
            _serial = new(port, 9600, Parity.None, 8, StopBits.One)
            {
                Handshake = Handshake.None, DtrEnable = false, RtsEnable = false,
                Encoding = Encoding.ASCII, ReadTimeout = 100, WriteTimeout = 500
            };
            _serial.Open();
        }
        return Read(token);
    }

    public ExternalDeviceState Execute(ExternalDeviceCommand command, Func<MatrixRoute, bool> isCurrent, CancellationToken token) =>
        Execute(command, () => true, token);

    internal DenonState Execute(ExternalDeviceCommand command, Func<bool> isVolumeTargetCurrent, CancellationToken token)
    {
        var state = Read(token);
        if (command.Command == "status") return state;
        if (command.Command is "power_on" or "power_off")
        {
            var on = command.Command == "power_on";
            if (state.Power == on) return state;
            Send(on ? "PWON" : "PWSTANDBY", token);
            var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 4;
            do
            {
                Pause(token, on ? 1000 : 200);
                state = Read(token);
                if (state.Power == on) return state;
            } while (Stopwatch.GetTimestamp() < deadline);
            throw new IOException("Denon power readback did not match the request.");
        }
        if (!state.Power) throw new InvalidOperationException("The Denon receiver is in standby.");
        if (command.Command is "mute_on" or "mute_off" or "mute_toggle")
        {
            var muted = command.Command == "mute_on" || command.Command == "mute_toggle" && state.Muted != true;
            if (state.Muted == muted) return state;
            Send(muted ? "MUON" : "MUOFF", token);
            Pause(token, 100);
            state = Read(token);
            if (state.Muted != muted) throw new IOException("Denon mute readback did not match the request.");
            return state;
        }
        if (command.Command == "volume_set")
        {
            var target = command.VolumeDb ?? throw new ArgumentException("A volume is required.");
            state = RampVolume(state, target, isVolumeTargetCurrent, token);
            return isVolumeTargetCurrent() && command.StereoThresholdDb is decimal threshold
                ? ConfirmStereoMode(state, threshold, command.StereoReturnThresholdDb ?? threshold, token) : state;
        }
        decimal? desired = command.Command switch
        {
            "volume_up" => state.VolumeDb is decimal current ? Math.Min(18, current + .5m) : -80,
            "volume_down" => state.VolumeDb > -80 ? state.VolumeDb - .5m : null,
            _ => throw new ArgumentException("Unsupported Denon command.")
        };
        if (desired != state.VolumeDb)
        {
            Send(VolumeCommand(desired), token);
            Pause(token, 100);
            state = Read(token);
            if (desired != state.VolumeDb) throw new IOException("Denon volume readback did not match the request.");
        }
        return state;
    }

    private DenonState RampVolume(DenonState state, decimal target, Func<bool> isCurrent, CancellationToken token)
    {
        _ = VolumeCommand(target); // Validate before sending any intermediate level.
        var start = state.VolumeDb ?? -80m; // The separate minimum setting is below the numeric scale.
        // Half-dB steps for typical adjustments, with a bounded number of writes for large moves.
        var step = Math.Max(.5m, Math.Ceiling(Math.Abs(target - start) * 2 / MaximumRampSteps) / 2);
        while (state.VolumeDb != target && isCurrent())
        {
            var current = state.VolumeDb ?? -80m;
            var next = current < target ? Math.Min(target, current + step) : Math.Max(target, current - step);
            Send(VolumeCommand(next), token);
            Pause(token, RampIntervalMilliseconds);
            state = next == target ? Read(token) : state with { VolumeDb = ReadVolume(token) };
            if (state.VolumeDb != next) throw new IOException("Denon volume readback did not match the ramp step.");
        }
        token.ThrowIfCancellationRequested();
        return state;
    }

    private DenonState Read(CancellationToken token)
    {
        var power = Query("PW?", reply => reply is "PWON" or "PWSTANDBY", token) == "PWON";
        if (!power) return new(false, null, null);
        var volume = ReadVolume(token);
        var mute = Query("MU?", reply => reply is "MUON" or "MUOFF", token) == "MUON";
        return new(true, volume, mute);
    }

    private decimal? ReadVolume(CancellationToken token)
    {
        var volume = Query("MV?", reply => TryParseVolume(reply, out _), token);
        _ = TryParseVolume(volume, out var db);
        return db;
    }

    private DenonState ConfirmStereoMode(DenonState state, decimal thresholdDb, decimal returnThresholdDb, CancellationToken token)
    {
        var observed = Query("MS?", reply => reply.StartsWith("MS", StringComparison.Ordinal) &&
            reply.Length is > 2 and <= 27 && reply[2] != '?', token);
        static bool IsFiveChannel(string reply) => reply is FiveChannelStereo or "MS5CH/7CH STEREO";
        var desired = state.VolumeDb > thresholdDb || (state.VolumeDb > returnThresholdDb && IsFiveChannel(observed))
            ? FiveChannelStereo : Stereo;
        bool Matches(string reply) => desired == FiveChannelStereo ? IsFiveChannel(reply) : reply == Stereo;
        if (!Matches(observed))
        {
            Send(desired, token);
            // The receiver can announce its old mode while switching.
            Pause(token, 200);
            observed = Query("MS?", Matches, token);
        }
        return state with { SoundMode = observed[2..] };
    }

    internal static bool TryParseVolume(string reply, out decimal? db)
    {
        db = null;
        if (reply == "MV99") return true; // Receiver's separate minimum setting.
        if (!reply.StartsWith("MV", StringComparison.Ordinal) || reply.Length is not (4 or 5) ||
            !int.TryParse(reply.AsSpan(2, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var level) || level > 98 ||
            (reply.Length == 5 && (reply[4] != '5' || level == 98))) return false;
        db = level - 80 + (reply.Length == 5 ? .5m : 0m);
        return true;
    }

    internal static string VolumeCommand(decimal? db)
    {
        if (db is null) return "MV99";
        if (db is < -80 or > 18 || db.Value * 2 != decimal.Truncate(db.Value * 2))
            throw new ArgumentOutOfRangeException(nameof(db));
        var level = db.Value + 80;
        return "MV" + decimal.Truncate(level).ToString("00", CultureInfo.InvariantCulture) +
            (level == decimal.Truncate(level) ? "" : "5");
    }

    private void Send(string command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (exchange is not null) { _ = exchange(command, token); return; }
        (_serial ?? throw new IOException("Denon serial connection is closed.")).Write(command + "\r");
    }

    private string Query(string command, Func<string, bool> accepts, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (exchange is not null)
        {
            var reply = exchange(command, token);
            return accepts(reply) ? reply : throw new IOException("Unexpected Denon status response.");
        }
        var serial = _serial ?? throw new IOException("Denon serial connection is closed.");
        serial.DiscardInBuffer();
        Send(command, token);
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
        var line = new StringBuilder();
        while (Stopwatch.GetTimestamp() < deadline)
        {
            token.ThrowIfCancellationRequested();
            int next;
            try { next = serial.ReadByte(); }
            catch (TimeoutException) { continue; }
            if (next == '\n') continue;
            if (next == '\r')
            {
                var reply = line.ToString();
                line.Clear();
                if (accepts(reply)) return reply;
                continue;
            }
            if (next < 0 || line.Length >= 136) throw new IOException("Invalid Denon serial response.");
            line.Append((char)next);
        }
        throw new TimeoutException($"Denon did not answer {command}.");
    }

    private void Pause(CancellationToken token, int milliseconds)
    {
        if (exchange is null && token.WaitHandle.WaitOne(milliseconds)) token.ThrowIfCancellationRequested();
    }

    public void Dispose() { _serial?.Dispose(); _serial = null; }
}
