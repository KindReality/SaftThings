using System.Net;
using System.Net.Http;
using System.Diagnostics;
using PhotoBooth.Diagnostics;

namespace Experience;

// One serialized background worker per Experience. No dispatcher or renderer
// callbacks, foreground activation, audio routing changes or network broadcasts.
internal sealed class SpotifyMonitor : IAsyncDisposable
{
    private readonly Func<SpotifyOptions> _options;
    private readonly Func<bool> _shouldObservePlayback;
    private readonly ISpotifyPlaybackClient _client;
    private readonly ISpotifyApplication _application;
    private readonly Action<string, object> _report;
    private readonly HttpClient? _http;
    private readonly CancellationTokenSource _stop = new();
    private Task? _worker;
    private volatile SpotifyMonitorStatus _current = new();
    private DateTimeOffset _nextPoll;
    private int _failures;
    private string? _applicationWarning, _connectionWarning;
    internal SpotifyMonitorStatus Current => _current;

    internal SpotifyMonitor(Func<SpotifyOptions> options, Func<bool> shouldObservePlayback)
    {
        _options = options;
        _shouldObservePlayback = shouldObservePlayback;
        _http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(8) };
        _client = new SpotifyPlaybackClient(_http, new(SpotifyAuthorizationStore.DefaultPath));
        _application = new SpotifyApplication();
        _report = (name, data) =>
        {
            if (name.EndsWith("Failed", StringComparison.Ordinal) || name == "SpotifyMonitoringUnavailable") Telemetry.Warning(name, data);
            else Telemetry.Info(name, data);
        };
    }

    internal SpotifyMonitor(Func<SpotifyOptions> options, Func<bool> shouldObservePlayback,
        ISpotifyPlaybackClient client, ISpotifyApplication application, Action<string, object> report)
    {
        _options = options;
        _shouldObservePlayback = shouldObservePlayback;
        _client = client;
        _application = application;
        _report = report;
    }

    internal void Start() => _worker ??= Task.Run(RunAsync);

    private async Task RunAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await PollAsync(DateTimeOffset.UtcNow, _stop.Token).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(5), _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    internal async Task PollAsync(DateTimeOffset now, CancellationToken cancellation)
    {
        var options = _options();
        if (!options.Enabled)
        {
            if (_current.Enabled) _report("SpotifyMonitoringDisabled", new { });
            _current = new() { Connection = "Disabled" };
            _nextPoll = default; _failures = 0; _applicationWarning = _connectionWarning = null;
            return;
        }
        int[] ids = [];
        try
        {
            ids = _application.ProcessIds();
            _applicationWarning = null;
        }
        catch (Exception ex)
        {
            Warn("SpotifyApplicationMonitorFailed", ex.GetType().Name);
        }
        var running = ids.Length != 0;
        if (!_current.ProcessIds.SequenceEqual(ids))
            _report("SpotifyApplicationChanged", new { Running = running, ProcessIds = ids });
        _current = _current with { Enabled = true, ApplicationRunning = running, ProcessIds = ids };
        if (!running || !_shouldObservePlayback())
        {
            _current = _current with
            {
                Connection = running ? "Idle" : "AppClosed",
                Playback = SpotifyPlayback.Empty, PlaybackStale = true,
                LastSuccessUtc = null, NextCheckUtc = null
            };
            return;
        }
        if (now < _nextPoll) return;
        var started = Stopwatch.GetTimestamp();
        try
        {
            var playback = await _client.ReadAsync(cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            var connection = playback is null ? "NotConnected" : "Connected";
            if (_current.Connection != connection || _current.PlaybackStale && playback is not null)
                _report("SpotifyMonitoringConnectionChanged", new { Connection = connection });
            if (playback is not null && !_current.Playback.SameSelection(playback))
                _report("SpotifyPlaybackChanged", playback);
            _failures = 0;
            _connectionWarning = null;
            var completed = now + Stopwatch.GetElapsedTime(started);
            var interval = playback switch
            {
                null => 900,
                { Playing: true } => options.PollIntervalSeconds,
                _ => 60
            };
            _nextPoll = completed.AddSeconds(Math.Max(interval, options.PollIntervalSeconds));
            _current = _current with
            {
                Connection = connection, Playback = playback ?? SpotifyPlayback.Empty, PlaybackStale = playback is null,
                LastCheckedUtc = completed, LastSuccessUtc = playback is null ? null : completed, NextCheckUtc = _nextPoll
            };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _failures = Math.Min(_failures + 1, 8);
            var delay = TimeSpan.FromSeconds(Math.Max(options.PollIntervalSeconds, Math.Min(900, 120 * Math.Pow(2, _failures - 1))));
            var connection = "Unavailable";
            if (ex is SpotifyApiException api)
            {
                if (api.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
                {
                    connection = "AuthorizationRequired";
                    delay = TimeSpan.FromSeconds(Math.Max(900, options.PollIntervalSeconds));
                }
                if (api.Status == HttpStatusCode.TooManyRequests)
                {
                    connection = "RateLimited";
                    delay = api.RetryAfter is { } retry && retry > delay ? retry : delay;
                }
            }
            var completed = now + Stopwatch.GetElapsedTime(started);
            _nextPoll = completed + delay;
            _current = _current with { Connection = connection, PlaybackStale = true, LastCheckedUtc = completed, NextCheckUtc = _nextPoll };
            Warn("SpotifyMonitoringUnavailable", connection + ":" + (ex is SpotifyApiException failure ? ((int)failure.Status).ToString() : ex.GetType().Name));
        }
    }

    private void Warn(string name, string reason)
    {
        ref var previous = ref (name == "SpotifyApplicationMonitorFailed" ? ref _applicationWarning : ref _connectionWarning);
        if (previous == reason) return;
        previous = reason;
        _report(name, new { Reason = reason, _current.NextCheckUtc });
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_worker is not null) await _worker.ConfigureAwait(false);
        _http?.Dispose();
        _stop.Dispose();
    }
}
