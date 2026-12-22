using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Text;
using PhotoBooth.Networking;

namespace Experience;

[System.Text.Json.Serialization.JsonDerivedType(typeof(MatrixState))]
[System.Text.Json.Serialization.JsonDerivedType(typeof(DenonState))]
internal abstract record ExternalDeviceState;
internal sealed record MatrixState(int[] Routes, bool[] OutputsEnabled) : ExternalDeviceState;
internal interface IExternalDeviceDriver : IDisposable
{
    ExternalDeviceState Start(CancellationToken token);
    ExternalDeviceState Execute(ExternalDeviceCommand command, Func<MatrixRoute, bool> isCurrent, CancellationToken token);
}

// The only transport supported here is the verified MT-VIKI serial protocol.
internal sealed class MtVikiMatrix(string port, Func<string, CancellationToken, string>? exchange = null) : IExternalDeviceDriver
{
    private SerialPort? _serial;
    ExternalDeviceState IExternalDeviceDriver.Start(CancellationToken token) => Start(token);
    ExternalDeviceState IExternalDeviceDriver.Execute(ExternalDeviceCommand command, Func<MatrixRoute, bool> isCurrent, CancellationToken token) => Execute(command, isCurrent, token);
    public MatrixState Start(CancellationToken token)
    {
        if (exchange is null)
        {
            _serial = new(port, 115200, Parity.None, 8, StopBits.One)
            {
                Handshake = Handshake.None, DtrEnable = false, RtsEnable = false,
                Encoding = Encoding.ASCII, ReadTimeout = 100, WriteTimeout = 500
            };
            _serial.Open();
        }
        if (Query("PING", "FHDM44MSAG", token) != "FHDM44MSAG") throw new IOException("The serial device is not a supported MT-VIKI matrix.");
        return Read(token); // Startup and reconnect never send SW commands.
    }

    public MatrixState Execute(ExternalDeviceCommand command, Func<MatrixRoute, bool> isCurrent, CancellationToken token)
    {
        var state = Read(token);
        if (command.Command == "status") return state;
        foreach (var route in command.Routes)
        {
            token.ThrowIfCancellationRequested();
            if (!isCurrent(route)) continue;
            if (state.Routes[route.Output - 1] == route.Input) continue;
            state = state with { Routes = ParseValues(Query($"SW {route.Input} {route.Output}", "SWS ", token), "SWS", 1, 4) };
        }
        state = Read(token);
        if (command.Routes.Any(r => isCurrent(r) && state.Routes[r.Output - 1] != r.Input))
            throw new IOException("Matrix routing readback did not match the requested routes.");
        return state;
    }

    private MatrixState Read(CancellationToken token) => new(
        ParseValues(Query("GetSW", "SWS ", token), "SWS", 1, 4),
        ParseValues(Query("GetOutput", "OutPutST ", token), "OutPutST", 0, 1).Select(v => v == 1).ToArray());

    internal static int[] ParseValues(string text, string prefix, int minimum, int maximum)
    {
        var fields = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5 || !fields[0].Equals(prefix, StringComparison.OrdinalIgnoreCase)) throw new IOException("Invalid matrix status response.");
        return fields.Skip(1).Select(s => int.TryParse(s, out var value) && value >= minimum && value <= maximum ? value :
            throw new IOException("Invalid matrix status value.")).ToArray();
    }

    private string Query(string command, string prefix, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (exchange is not null) return exchange(command, token);
        var serial = _serial ?? throw new IOException("Matrix serial connection is closed.");
        // Discard stale/unsolicited responses before each request, not between bytes of its reply.
        serial.DiscardInBuffer();
        serial.Write(command + "\r\n");
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
        var line = new StringBuilder();
        while (Stopwatch.GetTimestamp() < deadline)
        {
            token.ThrowIfCancellationRequested();
            int next;
            try { next = serial.ReadByte(); }
            catch (TimeoutException) { continue; }
            if (next == '\r') continue;
            if (next == '\n')
            {
                var reply = line.ToString().Trim(); line.Clear();
                if (reply.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return reply;
                continue;
            }
            if (next < 0 || line.Length >= 256) throw new IOException("Matrix reply exceeded the supported line length.");
            line.Append((char)next);
        }
        throw new TimeoutException($"Matrix did not answer {command} within two seconds.");
    }

    public void Dispose() { _serial?.Dispose(); _serial = null; }
}
