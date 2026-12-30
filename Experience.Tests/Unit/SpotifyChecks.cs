using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Experience;

internal static class SpotifyChecks
{
    internal static async Task Run()
    {
        new SpotifyOptions().Validate();
        var configured = new ExperienceOptions { Spotify = new() { Enabled = false, PollIntervalSeconds = 20 } };
        Check(ExperienceOptions.Parse(JsonSerializer.Serialize(configured)).Spotify == configured.Spotify, "Spotify settings survive the existing Experience configuration parser.");
        foreach (var invalid in new[] { double.NaN, 0, 4, 3601 })
        {
            try { (new SpotifyOptions { PollIntervalSeconds = invalid }).Validate(); throw new Exception("Invalid Spotify interval accepted."); }
            catch (ArgumentException) { }
        }
        var playback = Track();
        Check(playback.Title == "Song" && playback.Artist == "Artist" && playback.DeviceName == "Phone" && playback.DeviceId == "phone" && playback.PositionSeconds == 12.5,
            "Spotify track, progress and remote playback device are parsed independently from the local process.");
        using (var json = JsonDocument.Parse("""{"is_playing":false,"currently_playing_type":"episode","item":{"name":"Episode","show":{"name":"Show"}},"device":null}"""))
        {
            var episode = SpotifyPlayback.Parse(json.RootElement);
            Check(episode.Title == "Episode" && episode.Artist == "Show" && episode.DeviceId is null && !episode.Playing, "Paused episodes and missing device fields are safe.");
        }
        using (var json = JsonDocument.Parse("""{"is_playing":true,"currently_playing_type":"ad","item":null}"""))
            Check(SpotifyPlayback.Parse(json.RootElement).Title is null, "Ads and absent track metadata do not break monitoring.");
        var musicVideoTrack = new LiveTrack("track", "Your Woman", "White Town", "", null, 260);
        Check(YouTubeMusicLookup.Matches(musicVideoTrack, "White Town - Your Woman (Official HD Video)", "White Town"),
            "Official HD music videos are eligible for watch-page playback.");
        Check(!YouTubeMusicLookup.Matches(musicVideoTrack, "White Town - Your Woman (Official Video)", "Unofficial upload"),
            "An unofficial upload is not preferred as a music visual.");
        await KaraokeMetadataChecks();
        LiveStartPositions();
        await RecordingChecks();
        await ClientChecks();
        await MonitorChecks();
        OutputRecoveryChecks();
        var blocking = new BlockingClient();
        var worker = new SpotifyMonitor(() => new(), () => true, blocking, new Application { Ids = [1] }, (_, _) => { });
        worker.Start();
        await blocking.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await worker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Check(blocking.Cancelled, "Disposing the real monitoring worker cancels an in-flight lookup promptly.");
    }

    private static async Task KaraokeMetadataChecks()
    {
        const string approved = "UCwTRjvjVge51X-ILJ4i22ew";
        const string sample = "Fictional Artist - Imaginary Song";
        object Hit(string id, string label, string description = "", string channelId = approved) =>
            new { id = new { videoId = id }, snippet = new { title = sample + label, channelTitle = "Sing King", channelId, description } };
        var matches = JsonSerializer.Serialize(new
        {
            items = new[]
            {
                Hit("AAAAAAAAAAA", " &amp; Guest (Karaoke With Lyrics)", "Includes no lead vocals."),
                Hit("AAAAAAAAAAA", " (Karaoke With Lyrics)"),
                Hit("BBBBBBBBBBB", " (Karaoke With Lyrics)", "Contains a low-volume vocal guide."),
                Hit("CCCCCCCCCCC", " (Karaoke With Lyrics)", channelId: "unapproved"),
                Hit("DDDDDDDDDDD", " (Karaoke)"),
                Hit("EEEEEEEEEEE", " (Karaoke Preview With Lyrics)"),
                Hit("FFFFFFFFFFF", " (Karaoke With Lyrics)"),
                Hit("GGGGGGGGGGG", " (Karaoke With Lyrics)"),
                Hit("HHHHHHHHHHH", " (Karaoke With Lyrics)", "This version has no lyrics."),
                Hit("IIIIIIIIIII", " (Karaoke)", "Lyrics are displayed on screen. Lead vocals removed."),
                Hit("JJJJJJJJJJJ", " (Karaoke With Lyrics)"),
                Hit("invalid", " (Karaoke With Lyrics)"),
                Hit("KKKKKKKKKKK", " (Karaoke With Lyrics) [Official Audio]"),
                Hit("LLLLLLLLLLL", " (Karaoke With Lyrics)", "This upload uses a still image.")
            }
        });
        var handler = new Handler();
        using var http = new HttpClient(handler);
        handler.Replies.Enqueue(request =>
        {
            Check(request.RequestUri?.AbsolutePath == "/youtube/v3/search" &&
                request.RequestUri.Query.Contains("q=Sample%20Artist%20%26%20Demo%20karaoke%20with%20lyrics"),
                "Karaoke discovery sends the keyword and lyrics qualifier to the official search endpoint.");
            Check(request.Headers.GetValues("X-Goog-Api-Key").Single() == "fixture-key", "The search credential stays in the request header.");
            return Json(matches);
        });
        handler.Replies.Enqueue(request =>
        {
            Check(request.RequestUri?.AbsolutePath == "/youtube/v3/videos" &&
                request.RequestUri.Query.Split("&id=")[^1].Split(',').Order().SequenceEqual(
                    new[] { "AAAAAAAAAAA", "DDDDDDDDDDD", "EEEEEEEEEEE", "FFFFFFFFFFF", "GGGGGGGGGGG", "HHHHHHHHHHH",
                        "IIIIIIIIIII", "JJJJJJJJJJJ", "KKKKKKKKKKK", "LLLLLLLLLLL" }),
                "One official metadata request batches only the unique eligible video IDs.");
            return Json("""
                {"items":[
                {"id":"DDDDDDDDDDD","contentDetails":{"duration":"PT2M"},"statistics":{"viewCount":"0"}},
                {"id":"AAAAAAAAAAA","contentDetails":{"duration":"PT3M9S"},"statistics":{"viewCount":"411002","likeCount":"7"}},
                {"id":"EEEEEEEEEEE","contentDetails":{"duration":"PT2M"}},
                {"id":"GGGGGGGGGGG","contentDetails":{"duration":"PT40S"}},
                {"id":"HHHHHHHHHHH","contentDetails":{"duration":"PT2M"}},
                {"id":"IIIIIIIIIII","contentDetails":{"duration":"PT2M"}},
                {"id":"JJJJJJJJJJJ","contentDetails":{"duration":"malformed"},"statistics":{"viewCount":"-1","likeCount":"18446744073709551616"}},
                {"id":"KKKKKKKKKKK","contentDetails":{"duration":"PT2M"}},
                {"id":"LLLLLLLLLLL","contentDetails":{"duration":"PT2M"}},
                {"id":"XXXXXXXXXXX","contentDetails":{"duration":"PT2M"}}
                ]}
                """);
        });
        var videos = await YouTubeMusicLookup.LookupKaraokeAsync(http, "fixture-key", "Sample Artist & Demo", default);
        Check(videos.Length == 10 && handler.Methods.SequenceEqual(new[] { "GET", "GET" }),
            "Lookup preserves ordinary candidates while dropping invalid, duplicate, unapproved and guide-vocal results.");
        Check(videos[0] is { Id: "AAAAAAAAAAA", ChannelId: approved, Channel: "Sing King", DurationSeconds: 189, ViewCount: 411002, LikeCount: 7, HasKaraokeLyricsEvidence: true } &&
            videos[0].Title == sample + " & Guest (Karaoke With Lyrics)",
            "Karaoke metadata retains the full title, source channel, exact available counts and affirmative lyrics evidence.");
        Check(videos[1] is { Id: "DDDDDDDDDDD", ViewCount: 0, LikeCount: null, HasKaraokeLyricsEvidence: false } &&
            videos[2] is { Id: "EEEEEEEEEEE", DurationSeconds: 120, HasKaraokeLyricsEvidence: false } &&
            videos[3] is { Id: "FFFFFFFFFFF", DurationSeconds: null, HasKaraokeLyricsEvidence: false } &&
            videos[4] is { Id: "GGGGGGGGGGG", DurationSeconds: 40, HasKaraokeLyricsEvidence: false } &&
            videos[5] is { Id: "HHHHHHHHHHH", HasKaraokeLyricsEvidence: false } &&
            videos[6] is { Id: "IIIIIIIIIII", HasKaraokeLyricsEvidence: true } &&
            videos[7] is { Id: "JJJJJJJJJJJ", DurationSeconds: null, ViewCount: null, LikeCount: null, HasKaraokeLyricsEvidence: false } &&
            videos[8] is { Id: "KKKKKKKKKKK", DurationSeconds: 120, HasKaraokeLyricsEvidence: false } &&
            videos[9] is { Id: "LLLLLLLLLLL", DurationSeconds: 120, HasKaraokeLyricsEvidence: false },
            "Only affirmative lyrics and full-length metadata qualify. Unknown counts and duration stay unknown.");

        handler.Replies.Enqueue(_ => Json(matches));
        handler.Replies.Enqueue(_ => new(HttpStatusCode.ServiceUnavailable));
        var fallback = await YouTubeMusicLookup.LookupKaraokeAsync(http, "fixture-key", "Sample Artist", default);
        Check(fallback.Select(video => video.Id).SequenceEqual(videos.Select(video => video.Id)) &&
            fallback.All(video => video.DurationSeconds is null && !video.HasKaraokeLyricsEvidence),
            "A details failure keeps the existing links but cannot produce an evidence-backed recommendation.");

        handler.Replies.Enqueue(_ => Json("""{"items":[]}"""));
        var missing = await YouTubeMusicLookup.LookupKaraokeAsync(http, "fixture-key", "Sample Artist", default);
        Check(missing.Length == 0 && handler.Methods.Count == 5, "An empty search skips the details request.");
    }

    private static void LiveStartPositions()
    {
        const string item = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string track = "BBBBBBBBBBBBBBBBBBBBBB";
        const string video = "ABC_dEf12-3";
        Check(ExperienceHost.ParseLiveStart(item + ":" + track).PositionMs is null &&
              ExperienceHost.ParseLiveStart(item + ":" + track + ":0").PositionMs == 0 &&
              ExperienceHost.ParseLiveStart(item + ":" + track + ":17125").PositionMs == 17125 &&
              ExperienceHost.ParseLiveStart(item + ":" + track + ":86400000").PositionMs == 86400000,
            "Live start offsets preserve legacy requests and distinguish explicit zero from an absent position.");
        Check(ExperienceHost.ParseLiveStart(item + ":" + video + ":20450", youtube: true).PositionMs == 20450,
            "Owned YouTube audio accepts the same validated millisecond offset.");
        foreach (var suffix in new[] { ":", ":-1", ":+1", ": 1", ":1.5", ":86400001", ":100000000", ":1:2" })
        {
            try
            {
                ExperienceHost.ParseLiveStart(item + ":" + track + suffix);
                throw new Exception("Invalid Live offset was accepted.");
            }
            catch (ArgumentException) { }
        }
        try
        {
            ExperienceHost.ParseLiveStart(item + ":" + video + ":0", youtube: true, allowPosition: false);
            throw new Exception("Muted Live visual unexpectedly accepted an offset.");
        }
        catch (ArgumentException) { }
        Check(true, "Malformed offsets and positions on the muted visual path are rejected.");
    }

    private static void OutputRecoveryChecks()
    {
        var now = DateTimeOffset.UtcNow;
        var phone = Track() with { ItemId = "spotify:track:4ACxa9buEUnOdYEoPcnMpi" };
        var beta = phone with { DeviceName = "BETA", DeviceId = "beta", DeviceType = "Computer" };
        var recovery = new SpotifyOutputRecovery("BETA");
        SpotifyMonitorStatus Observed(SpotifyPlayback playback, int seconds) => new()
        {
            ApplicationRunning = true, PlaybackStale = false, Connection = "Connected",
            LastSuccessUtc = now.AddSeconds(seconds), Playback = playback
        };
        Check(recovery.Observe(Observed(phone, 1), now) is null, "An idle presentation never reclaims phone playback.");
        recovery.Start(beta, now);
        var decision = recovery.Observe(Observed(phone, 1), now);
        Check(decision?.Id == "4ACxa9buEUnOdYEoPcnMpi" && recovery.Owns(decision), "Recover the recording verified on BETA.");
        Check(recovery.Observe(Observed(phone, 2), now.AddSeconds(2)) is null, "Do not repeat the transfer within the retry interval.");
        recovery.Observe(Observed(phone with { ItemId = "spotify:track:3UBItNVbFQiVC5hBQlBvnr" }, 15), now.AddSeconds(15));
        Check(!recovery.Owns(decision!) && recovery.Observe(Observed(phone, 20), now.AddSeconds(20)) is null,
            "Unrelated phone playback ends the managed presentation's ownership.");
        recovery.Start(beta, now);
        var alpha = beta with { DeviceName = "ALPHA", DeviceId = "alpha" };
        Check(recovery.Observe(Observed(alpha, 1), now) is null && recovery.Observe(Observed(phone, 2), now) is null,
            "A handoff to another computer ends ownership.");
    }

    private static async Task RecordingChecks()
    {
        const string original = "4ACxa9buEUnOdYEoPcnMpi", actual = "3UBItNVbFQiVC5hBQlBvnr", unrelated = "0123456789012345678901";
        const string isrc = "GBABC9700001";
        string Catalog(string id, string? recording, string? linked = null) => JsonSerializer.Serialize(new
        {
            id, name = "Your Woman", type = "track", duration_ms = 259893,
            external_ids = new { isrc = recording }, linked_from = new { id = linked }
        });
        string Player(string id, string? recording, string? linked = null, string deviceId = "beta", string deviceType = "Computer",
            bool playing = true, string deviceName = "BETA", int volume = 100, int progressMs = 17000) => JsonSerializer.Serialize(new
        {
            is_playing = playing, currently_playing_type = "track", progress_ms = progressMs, repeat_state = "off", shuffle_state = false,
            item = new { uri = "spotify:track:" + id, name = "Your Woman", external_ids = new { isrc = recording }, linked_from = new { id = linked } },
            device = new { id = deviceId, name = deviceName, type = deviceType, is_active = true, is_restricted = false, volume_percent = volume }
        });
        using var selectedJson = JsonDocument.Parse(Catalog(original, isrc));
        var selected = SpotifyPlaybackClient.ParseLiveTrack(selectedJson.RootElement)!;
        using var relinked = JsonDocument.Parse(Player(actual, null, original));
        using var sameRecording = JsonDocument.Parse(Player(actual, isrc.ToLowerInvariant()));
        using var otherRecording = JsonDocument.Parse(Player(unrelated, "GBABC9700002"));
        using var noRecording = JsonDocument.Parse(Player(unrelated, null));
        Check(selected.Matches(SpotifyPlayback.Parse(relinked.RootElement)), "Spotify's linked_from confirms an alternative market track ID.");
        Check(selected.Matches(SpotifyPlayback.Parse(sameRecording.RootElement)), "A verified matching ISRC confirms the same recording across catalog IDs.");
        Check(!selected.Matches(SpotifyPlayback.Parse(otherRecording.RootElement)) && !selected.Matches(SpotifyPlayback.Parse(noRecording.RootElement)),
            "Identical song titles without verified recording identity are never enough to claim ownership.");
        var pixies = new LiveTrack("5BP0oaQ1VhuaznT77CBXQp", "Where Is My Mind?", "Pixies", "", null, 231.666,
            Isrc: "GBAFL9700100");
        var remaster = new SpotifyPlayback { ItemId = "7wCmS9TTVUcIhRalDYFgPy", Title = "Where Is My Mind? - 2007 Remaster",
            Artist = "Pixies", DurationSeconds = 234.973, Isrc = "GBAFL0700145", Type = "track" };
        Check(pixies.MatchesRemaster(remaster) && !pixies.MatchesRemaster(remaster with { Artist = "Another Artist" }) &&
              !pixies.MatchesRemaster(remaster with { Title = "Where Is My Mind? - Live" }),
            "Live accepts a close remaster of the requested song while excluding other artists and live versions.");
        using var relinkedCatalog = JsonDocument.Parse(Catalog(actual, null, original));
        using var originalPlayer = JsonDocument.Parse(Player(original, null));
        Check(SpotifyPlaybackClient.ParseLiveTrack(relinkedCatalog.RootElement)!.Matches(SpotifyPlayback.Parse(originalPlayer.RootElement)),
            "A catalog result relinked from the original ID matches that original playing ID.");

        var directory = Path.Combine(Path.GetTempPath(), "SpotifyRecordingChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SpotifyAuthorizationStore(Path.Combine(directory, "authorization.dat"));
            await store.SaveAsync(new SpotifyAuthorization(new string('a', 32), "test-access", "test-refresh", DateTimeOffset.UtcNow.AddHours(1),
                "user-read-playback-state user-modify-playback-state"), default);
            var handler = new Handler(); using var http = new HttpClient(handler);
            var client = new SpotifyPlaybackClient(http, store);
            handler.Replies.Enqueue(_ => Json(Player(actual, isrc)));
            handler.Replies.Enqueue(request =>
            {
                Check(request.Method == HttpMethod.Put &&
                      request.RequestUri!.PathAndQuery == "/v1/me/player/seek?position_ms=0&device_id=beta",
                    "Spotify-only restarts the confirmed song in place without changing the queue.");
                return new(HttpStatusCode.NoContent);
            });
            await client.RewindLiveLocalAsync("BETA", selected, actual, "beta", default);
            handler.Replies.Enqueue(_ => Json(Player(unrelated, null)));
            try
            {
                await client.RewindLiveLocalAsync("BETA", selected, actual, "beta", default);
                throw new Exception("An unrelated Spotify track was rewound.");
            }
            catch (InvalidOperationException)
            {
                Check(handler.Replies.Count == 0 && handler.Methods.Last() == "GET",
                    "Spotify-only refuses to rewind an unrelated song.");
            }
            const string targets = """{"devices":[{"id":"beta","name":"BETA","type":"Computer","is_active":false,"is_restricted":false}]}""";
            handler.Replies.Enqueue(_ => Json(targets));
            handler.Replies.Enqueue(_ => Json(Player(actual, null, deviceId: "phone", deviceType: "Smartphone", deviceName: "Phone")));
            handler.Replies.Enqueue(request =>
            {
                Check(request.Method == HttpMethod.Put && request.RequestUri!.PathAndQuery == "/v1/me/player",
                    "Reclaim transfers playback through Connect without playing the track again.");
                using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                Check(body.RootElement.GetProperty("device_ids")[0].GetString() == "beta" &&
                      !body.RootElement.TryGetProperty("play", out _), "Transfer preserves playback state and selects BETA.");
                return new(HttpStatusCode.NoContent);
            });
            Check(await client.RestoreLiveDestinationAsync(selected, actual, null, "BETA", default) == "beta",
                "A confirmed Live recording can be reclaimed from the phone.");
            handler.Replies.Enqueue(_ => Json(targets));
            handler.Replies.Enqueue(_ => Json(Player(unrelated, null, deviceId: "phone", deviceType: "Smartphone", deviceName: "Phone")));
            Check(await client.RestoreLiveDestinationAsync(selected, actual, null, "BETA", default) is null && handler.Replies.Count == 0,
                "An unrelated recording is not transferred.");
            handler.Replies.Enqueue(_ => Json(targets));
            handler.Replies.Enqueue(_ => Json(Player(unrelated, null, deviceId: "phone", deviceType: "Smartphone", deviceName: "Phone")));
            handler.Replies.Enqueue(_ => new(HttpStatusCode.NoContent));
            Check(await client.RestoreLiveDestinationAsync(selected, actual, unrelated, "BETA", default) == "beta",
                "A just-transitioned, committed next recording can be transferred.");
            handler.Replies.Enqueue(_ => Json(targets));
            handler.Replies.Enqueue(_ => Json(Player(actual, null)));
            Check(await client.RestoreLiveDestinationAsync(selected, actual, null, "BETA", default) == "beta" && handler.Replies.Count == 0,
                "An already restored destination requires no additional transfer.");
            handler.Replies.Enqueue(request =>
            {
                Check(request.Method == HttpMethod.Get && request.RequestUri!.PathAndQuery == "/v1/me/player/queue",
                    "Live inspects Spotify's native queue with a read-only request.");
                return Json("""{"currently_playing":{"name":"Current"},"queue":[{"name":"Next"},{"name":"Later"}]}""");
            });
            Check(await client.LiveNativeQueueCountAsync(default) == 2, "Only upcoming Spotify entries count toward a native-queue warning.");
            handler.Replies.Enqueue(_ => Json(Catalog(unrelated, "GBABC9700002")));
            handler.Replies.Enqueue(_ => Json("{\"queue\":[]}"));
            handler.Replies.Enqueue(_ => Json(Player(original, isrc)
                .Replace("\"name\":\"Your Woman\"", "\"name\":\"Your Woman\",\"duration_ms\":259893")));
            handler.Replies.Enqueue(request =>
            {
                Check(request.Method == HttpMethod.Post && request.RequestUri!.PathAndQuery.Contains("/v1/me/player/queue?uri=") &&
                    request.RequestUri.PathAndQuery.EndsWith("&device_id=beta"), "Commit a single upcoming recording explicitly to Beta early in the current song.");
                return new(HttpStatusCode.NoContent);
            });
            handler.Replies.Enqueue(_ => Json("{\"queue\":[" + Catalog(unrelated, "GBABC9700002") + "]}"));
            var native = await client.CommitLiveNextAsync(selected, original, unrelated, "BETA", default, "beta");
            Check(native.Count == 1 && native.FirstTrackId == unrelated, "Verify the committed next recording through Spotify's queue.");
            handler.Replies.Enqueue(_ => Json("""{"devices":[{"id":"beta","name":"BETA","type":"Computer","is_active":true,"is_restricted":false}]}"""));
            var submitted = false;
            handler.Replies.Enqueue(_ => Json(Player(unrelated, "GBABC9700002", playing: false, volume: 25)));
            handler.Replies.Enqueue(request =>
            {
                Check(!submitted && request.Method == HttpMethod.Put &&
                      request.RequestUri!.PathAndQuery == "/v1/me/player/volume?volume_percent=100&device_id=beta",
                    "Live sets its verified Beta Spotify player to 100% before submitting playback.");
                return new(HttpStatusCode.NoContent);
            });
            handler.Replies.Enqueue(_ => Json(Player(unrelated, "GBABC9700002", playing: false)));
            handler.Replies.Enqueue(request =>
            {
                Check(submitted && request.Method == HttpMethod.Put && request.RequestUri!.PathAndQuery == "/v1/me/player/play?device_id=beta",
                    "Live sends one play request to its verified Beta device.");
                return new(HttpStatusCode.NoContent);
            });
            handler.Replies.Enqueue(_ => Json(Player(actual, null)));
            handler.Replies.Enqueue(request =>
            {
                Check(request.RequestUri!.PathAndQuery == "/v1/tracks/" + actual, "Missing playback ISRC is verified from the actual Spotify catalog ID.");
                return Json(Catalog(actual, isrc));
            });
            var confirmed = await client.PlayLiveTrackAsync(selected, "BETA", default, beforeSubmission: () => submitted = true);
            Check(SpotifyPlayback.TrackId(confirmed.ItemId) == actual && confirmed.Isrc == isrc && confirmed.PositionSeconds == 17,
                "Relinked playback is confirmed on the first successful readback without replaying the recording.");
            handler.Replies.Enqueue(_ => Json("""{"devices":[{"id":"beta","name":"BETA","type":"Computer","is_active":true,"is_restricted":false}]}"""));
            handler.Replies.Enqueue(_ => Json(Player(unrelated, "GBABC9700002", playing: false)));
            handler.Replies.Enqueue(_ => Json(Player(actual, isrc)));
            submitted = false;
            confirmed = await client.PlayLiveTrackAsync(selected, "BETA", default, beforeSubmission: () => submitted = true);
            Check(!submitted && SpotifyPlayback.TrackId(confirmed.ItemId) == actual && handler.Replies.Count == 0,
                "Live leaves a natural transition alone and skips a volume write when Spotify already reports 100%.");
            const string betaDevice = """{"devices":[{"id":"beta","name":"BETA","type":"Computer","is_active":true,"is_restricted":false}]}""";
            foreach (var offsetMs in new[] { 0, 17125 })
            {
                handler.Replies.Enqueue(_ => Json(betaDevice));
                handler.Replies.Enqueue(_ => Json(Player(original, isrc, playing: false)));
                handler.Replies.Enqueue(_ => Json(Player(original, isrc, playing: false)));
                handler.Replies.Enqueue(request =>
                {
                    using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                    Check(request.Method == HttpMethod.Put && request.RequestUri!.PathAndQuery == "/v1/me/player/play?device_id=beta" &&
                          body.RootElement.GetProperty("uris")[0].GetString() == "spotify:track:" + original &&
                          body.RootElement.GetProperty("position_ms").GetInt32() == offsetMs,
                        "Timed Live playback selects the exact track, device, and position in the same request.");
                    return new(HttpStatusCode.NoContent);
                });
                handler.Replies.Enqueue(_ => Json(Player(original, isrc, progressMs: offsetMs)));
                confirmed = await client.PlayLiveTrackAsync(selected, "BETA", default, positionSeconds: offsetMs / 1000d);
                Check(confirmed.PositionSeconds == offsetMs / 1000d && handler.Replies.Count == 0,
                    "Timed Live playback verifies the requested recording after one start and no separate seek.");
            }
            handler.Replies.Enqueue(_ => Json(betaDevice));
            handler.Replies.Enqueue(_ => Json(Player(original, isrc, playing: false)));
            handler.Replies.Enqueue(_ => Json(Player(original, isrc)));
            submitted = false;
            try
            {
                await client.PlayLiveTrackAsync(selected, "BETA", default, positionSeconds: 0,
                    beforeSubmission: () => submitted = true);
                throw new Exception("Timed Live playback unexpectedly adopted an already playing track.");
            }
            catch (InvalidOperationException)
            {
                Check(!submitted && handler.Replies.Count == 0,
                    "An explicit zero start neither adopts nor interrupts playback that began during preflight.");
            }
            handler.Replies.Enqueue(_ => Json(Player(actual, null)));
            handler.Replies.Enqueue(request =>
            {
                Check(request.Method == HttpMethod.Put && request.RequestUri!.PathAndQuery == "/v1/me/player/pause?device_id=beta",
                    "Stopping Live pauses its verified owned recording even when subsequent playback omits ISRC.");
                return new(HttpStatusCode.NoContent);
            });
            await client.PauseLiveLocalAsync("BETA", selected, default, actual, "beta");
            var calls = handler.Calls;
            handler.Replies.Enqueue(_ => Json(Player(unrelated, "GBABC9700002")));
            await client.PauseLiveLocalAsync("BETA", selected, default, actual, "beta");
            handler.Replies.Enqueue(_ => Json(Player(actual, isrc, deviceId: "different")));
            await client.PauseLiveLocalAsync("BETA", selected, default, actual, "beta");
            handler.Replies.Enqueue(_ => Json(Player(actual, isrc, deviceType: "Speaker")));
            await client.PauseLiveLocalAsync("BETA", selected, default, actual, "beta");
            Check(handler.Calls == calls + 3 && handler.Methods.TakeLast(3).All(method => method == "GET"),
                "A different recording, changed device identity, or non-computer destination is not paused by Live cleanup.");
            handler.Replies.Enqueue(_ => Json(Player(actual, null, playing: false)));
            handler.Replies.Enqueue(request =>
            {
                Check(request.Method == HttpMethod.Put && request.RequestUri!.PathAndQuery == "/v1/me/player/play?device_id=beta" &&
                      request.Content is null, "Resuming Live preserves the exact paused recording and position on Beta.");
                return new(HttpStatusCode.NoContent);
            });
            await client.ResumeLiveLocalAsync("BETA", selected, default, actual, "beta");
            calls = handler.Calls;
            handler.Replies.Enqueue(_ => Json(Player(unrelated, "GBABC9700002", playing: false)));
            await client.ResumeLiveLocalAsync("BETA", selected, default, actual, "beta");
            handler.Replies.Enqueue(_ => Json(Player(actual, isrc, deviceId: "different", playing: false)));
            await client.ResumeLiveLocalAsync("BETA", selected, default, actual, "beta");
            handler.Replies.Enqueue(_ => Json(Player(actual, isrc, playing: true)));
            await client.ResumeLiveLocalAsync("BETA", selected, default, actual, "beta");
            Check(handler.Calls == calls + 3 && handler.Methods.TakeLast(3).All(method => method == "GET"),
                "Resuming Live is idempotent and does not play a different recording or device.");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static SpotifyPlayback Track()
    {
        using var json = JsonDocument.Parse("""{"is_playing":true,"currently_playing_type":"track","progress_ms":12500,"item":{"uri":"spotify:track:sample","name":"Song","duration_ms":90000,"artists":[{"name":"Artist"}],"album":{"name":"Album"}},"device":{"id":"phone","name":"Phone","type":"Smartphone","is_active":true}}""");
        return SpotifyPlayback.Parse(json.RootElement);
    }

    private static async Task ClientChecks()
    {
        var directory = Path.Combine(Path.GetTempPath(), "SpotifyChecks-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "authorization.dat");
            var store = new SpotifyAuthorizationStore(path);
            var session = new SpotifyAuthorization(new string('a', 32), "test-access", "test-refresh", DateTimeOffset.UtcNow.AddHours(1), "user-read-playback-state");
            var handler = new Handler(); using var http = new HttpClient(handler);
            var client = new SpotifyPlaybackClient(http, store);
            Check(await client.ReadAsync(default) is null && handler.Calls == 0, "An unconnected machine makes no Spotify API requests and opens no consent UI.");
            await store.SaveAsync(session, default);
            Check(!Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path)).Contains("test-access") && await store.ReadAsync(default) == session,
                "Authorization round-trips using current-user DPAPI, with no plaintext token file.");
            handler.Replies.Enqueue(_ => new(HttpStatusCode.NoContent));
            Check(await client.ReadAsync(default) == SpotifyPlayback.Empty && handler.Methods.Last() == "GET" && handler.Addresses.Last() == "https://api.spotify.com/v1/me/player",
                "HTTP204 clears playback without treating a silent account as an error.");
            Check(handler.Bearer == "test-access", "Playback lookup uses the authorized token.");

            handler.Replies.Enqueue(_ => new(HttpStatusCode.Unauthorized));
            handler.Replies.Enqueue(request =>
            {
                Check(request.Method == HttpMethod.Post && request.RequestUri!.AbsoluteUri == "https://accounts.spotify.com/api/token", "Expired authorization is renewed only at Spotify's token endpoint.");
                return Json("""{"access_token":"renewed-access","expires_in":3600}""");
            });
            handler.Replies.Enqueue(_ => new(HttpStatusCode.NoContent));
            await client.ReadAsync(default);
            var saved = await store.ReadAsync(default);
            Check(saved!.AccessToken == "renewed-access" && saved.RefreshToken == "test-refresh" && saved.Scope == session.Scope,
                "HTTP401 refreshes once and preserves refresh token and scope when Spotify omits replacements.");
            Check(handler.Bearer == "renewed-access", "The retry uses the renewed token.");

            await store.SaveAsync(session with { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(-1) }, default);
            handler.Replies.Enqueue(_ => Json("""{"access_token":"next-access","refresh_token":"next-refresh","expires_in":3600}"""));
            handler.Replies.Enqueue(_ => Json("""{"is_playing":false,"item":null,"device":null}"""));
            await client.ReadAsync(default);
            Check((await store.ReadAsync(default))!.RefreshToken == "next-refresh", "A rotated refresh token is saved before the next playback query.");

            handler.Replies.Enqueue(_ => new(HttpStatusCode.Unauthorized));
            handler.Replies.Enqueue(_ => Json("""{"access_token":"once-more","expires_in":3600}"""));
            handler.Replies.Enqueue(_ => new(HttpStatusCode.Unauthorized));
            try { await client.ReadAsync(default); throw new Exception("Repeated HTTP401 accepted."); }
            catch (SpotifyApiException ex) { Check(ex.Status == HttpStatusCode.Unauthorized && handler.Replies.Count == 0, "Repeated HTTP401 stops after one refresh and retry."); }
            handler.Replies.Enqueue(_ => new(HttpStatusCode.Forbidden));
            try { await client.ReadAsync(default); throw new Exception("Forbidden accepted."); }
            catch (SpotifyApiException ex) { Check(ex.Status == HttpStatusCode.Forbidden, "An unavailable development-mode endpoint is reported without retrying or changing playback."); }

            await store.SaveAsync(session with { Scope = session.Scope + " user-modify-playback-state" }, default);
            const string playlistId = "0123456789012345678901";
            static HttpResponseMessage Player(bool shuffle) => Json(shuffle
                ? """{"shuffle_state":true,"device":{"id":"speaker","is_active":true}}"""
                : """{"shuffle_state":false,"device":{"id":"speaker","is_active":true}}""");
            var firstRequest = handler.Calls;
            handler.Replies.Enqueue(_ => Player(false));
            handler.Replies.Enqueue(_ => new(HttpStatusCode.NoContent));
            handler.Replies.Enqueue(_ => Player(false));
            handler.Replies.Enqueue(_ => Player(true));
            handler.Replies.Enqueue(request =>
            {
                var payload = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                using var body = JsonDocument.Parse(payload);
                Check(body.RootElement.GetProperty("context_uri").GetString() == "spotify:playlist:" + playlistId,
                    "Start the playlist as the playback context.");
                return new(HttpStatusCode.NoContent);
            });
            await client.ChangePlaybackAsync("playlist", playlistId, default);
            Check(handler.Addresses.Skip(firstRequest).Select(address => new Uri(address).PathAndQuery).SequenceEqual([
                "/v1/me/player", "/v1/me/player/shuffle?state=true&device_id=speaker", "/v1/me/player",
                "/v1/me/player", "/v1/me/player/play?device_id=speaker"]),
                "Wait for shuffle confirmation and pin playback to the same device without appending to the queue.");

            firstRequest = handler.Calls;
            const string availableDevices = """{"devices":[{"id":"speaker","name":"Everywhere","is_active":true,"is_restricted":false},{"id":"local","name":"BETA","is_active":false,"is_restricted":false}]}""";
            handler.Replies.Enqueue(_ => Json(availableDevices));
            handler.Replies.Enqueue(_ => Json("""{"device":{"id":"speaker","name":"Everywhere","is_active":true}}"""));
            handler.Replies.Enqueue(_ => Json(availableDevices));
            handler.Replies.Enqueue(request =>
            {
                using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                Check(body.RootElement.GetProperty("device_ids")[0].GetString() == "local", "Selecting Spotify on a computer transfers only to its local Connect device.");
                return new(HttpStatusCode.NoContent);
            });
            handler.Replies.Enqueue(_ => Json("""{"device":{"id":"local","name":"BETA","is_active":true}}"""));
            var local = await client.ActivateLocalDeviceAsync("BETA", default);
            Check(local.DeviceName == "BETA" && local.DeviceActive && handler.Calls == firstRequest + 5,
                "Local activation is host-aware and returns the confirmed Connect destination without waiting for another poll.");

            // Live never selects an identically named speaker or phone; it must
            // find and verify Beta's actual computer Connect device.
            const string liveDevices = """{"devices":[{"id":"speaker","name":"BETA","type":"Speaker","is_active":true,"is_restricted":false},{"id":"beta","name":"BETA","type":"Computer","is_active":false,"is_restricted":false}]}""";
            handler.Replies.Enqueue(_ => Json(liveDevices));
            handler.Replies.Enqueue(_ => Json("""{"device":{"id":"speaker","name":"BETA","type":"Speaker","is_active":true}}"""));
            handler.Replies.Enqueue(_ => Json(liveDevices));
            handler.Replies.Enqueue(request =>
            {
                using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                Check(body.RootElement.GetProperty("device_ids")[0].GetString() == "beta", "Live transfers to the Beta computer only.");
                return new(HttpStatusCode.NoContent);
            });
            handler.Replies.Enqueue(_ => Json("""{"device":{"id":"beta","name":"BETA","type":"Computer","is_active":true}}"""));
            var liveDevice = await client.ActivateLocalDeviceAsync("BETA", default, requireComputer: true);
            Check(liveDevice.DeviceId == "beta" && liveDevice.DeviceType == "Computer", "Live verifies the Beta computer identity.");

            firstRequest = handler.Calls;
            handler.Replies.Enqueue(_ => Json("""{"shuffle_state":false,"device":{"id":"speaker","is_active":true},"actions":{"disallows":{"toggling_shuffle":true}}}"""));
            handler.Replies.Enqueue(_ => new(HttpStatusCode.NoContent));
            handler.Replies.Enqueue(_ => Json("""{"is_playing":true,"shuffle_state":false,"context":{"uri":"spotify:playlist:0123456789012345678901"},"device":{"id":"speaker","is_active":true}}"""));
            handler.Replies.Enqueue(_ => new(HttpStatusCode.NoContent));
            await client.ChangePlaybackAsync("playlist", playlistId, default);
            Check(handler.Addresses.Skip(firstRequest).Select(address => new Uri(address).PathAndQuery).SequenceEqual([
                "/v1/me/player", "/v1/me/player/play?device_id=speaker", "/v1/me/player", "/v1/me/player/shuffle?state=true&device_id=speaker"]),
                "When shuffle is disallowed on an idle player, start the playlist first and enable shuffle once it is available.");

            firstRequest = handler.Calls;
            handler.Replies.Enqueue(_ => Player(false));
            handler.Replies.Enqueue(_ => new(HttpStatusCode.Forbidden));
            try { await client.ChangePlaybackAsync("playlist", playlistId, default); throw new Exception("Rejected shuffle accepted."); }
            catch (SpotifyApiException ex)
            {
                Check(ex.Status == HttpStatusCode.Forbidden && handler.Calls == firstRequest + 2,
                    "A shuffle rejection prevents playlist playback.");
            }

            await store.SaveAsync(session with { ClientId = Guid.NewGuid().ToString("N") }, default);
            handler.Replies.Enqueue(_ => new(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(7)) },
                Content = new StringContent("""{"error":{"status":429,"reason":"QUOTA_EXCEEDED"}}""")
            });
            try { await client.ReadAsync(default); throw new Exception("Rate limit accepted."); }
            catch (SpotifyApiException ex)
            {
                Check(ex.Status == HttpStatusCode.TooManyRequests && ex.QuotaExceeded && ex.RetryAt > DateTimeOffset.UtcNow &&
                    ex.RetryAfter == TimeSpan.FromMinutes(7), "Spotify Retry-After and quota status are preserved.");
            }
            firstRequest = handler.Calls;
            var searchClient = new SpotifyPlaybackClient(http, store);
            try { await searchClient.SearchLiveAsync("sample", 0, default); throw new Exception("Search bypassed the cooldown."); }
            catch (SpotifyApiException ex)
            {
                Check(ex.QuotaExceeded && handler.Calls == firstRequest,
                    "A second Spotify client observes the same window without another request.");
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    private static async Task MonitorChecks()
    {
        var client = new Client(); var app = new Application(); var events = new List<(string Name, object Data)>();
        var options = new SpotifyOptions();
        var ownsPlayback = false;
        await using var monitor = new SpotifyMonitor(() => options, () => ownsPlayback, client, app,
            (name, data) => events.Add((name, data)));
        var now = DateTimeOffset.UtcNow;
        await monitor.PollAsync(now.AddSeconds(-2), default);
        Check(client.Calls == 0 && monitor.Current.Connection == "AppClosed", "A closed Spotify app makes no background requests.");
        client.Playback = Track();
        app.Ids = [1, 2];
        await monitor.PollAsync(now.AddSeconds(-1), default);
        Check(client.Calls == 0 && monitor.Current.ApplicationRunning && monitor.Current.Connection == "Idle",
            "An open Spotify app makes no background requests while Experience has no selected Spotify output.");
        ownsPlayback = true;
        await monitor.PollAsync(now, default);
        Check(monitor.Current.ApplicationRunning && monitor.Current.Playback.DeviceName == "Phone",
            "A local Spotify process does not imply playback is local, and an existing instance is left alone.");
        client.Playback = Track() with { PositionSeconds = 20 };
        await monitor.PollAsync(now.AddSeconds(5), default);
        Check(client.Calls == 1, "Process checks do not poll the Web API ahead of its interval.");
        await monitor.PollAsync(now.AddSeconds(16), default);
        Check(client.Calls == 2 && events.Count(e => e.Name == "SpotifyPlaybackChanged") == 1 && monitor.Current.Playback.PositionSeconds == 20,
            "Progress stays current without logging the same track every poll.");
        client.Playback = Track() with { DeviceName = "Speaker", DeviceId = "speaker" };
        await monitor.PollAsync(now.AddSeconds(32), default);
        Check(events.Count(e => e.Name == "SpotifyPlaybackChanged") == 2, "A Connect device transfer is observed even when the track stays the same.");
        client.Failure = new SpotifyApiException("rate limited", HttpStatusCode.TooManyRequests, TimeSpan.FromMinutes(7));
        await monitor.PollAsync(now.AddSeconds(48), default);
        Check(monitor.Current.PlaybackStale && monitor.Current.Connection == "RateLimited" && monitor.Current.NextCheckUtc >= now.AddSeconds(48).AddMinutes(7),
            "Rate limiting retains the last known track as stale and respects Retry-After.");
        await monitor.PollAsync(now.AddSeconds(80), default);
        Check(client.Calls == 4, "Backoff prevents another API call while rate limited.");
        client.Failure = null; client.Playback = SpotifyPlayback.Empty;
        await monitor.PollAsync(now.AddMinutes(10), default);
        Check(!monitor.Current.PlaybackStale && monitor.Current.Playback.Title is null && monitor.Current.Connection == "Connected", "Monitoring recovers and clears an ended playback after backoff.");
        var calls = client.Calls;
        await monitor.PollAsync(now.AddMinutes(10).AddSeconds(16), default);
        Check(client.Calls == calls, "An idle Spotify player checks less often even while the output is selected.");

        app.Ids = [];
        await monitor.PollAsync(now.AddMinutes(12), default);
        Check(client.Calls == calls && monitor.Current.PlaybackStale && monitor.Current.Connection == "AppClosed",
            "Closing Spotify stops account checks even when the previously selected output remains open.");
        app.Ids = [3];
        ownsPlayback = false;
        await monitor.PollAsync(now.AddMinutes(13), default);
        Check(client.Calls == calls && monitor.Current.ProcessIds.SequenceEqual([3]),
            "An app restart is detected locally without an account check.");
        options = options with { Enabled = false };
        ownsPlayback = true;
        await monitor.PollAsync(now.AddMinutes(14), default);
        Check(client.Calls == calls && monitor.Current.Connection == "Disabled" && monitor.Current.Playback.Title is null,
            "Disabling monitoring stops polling and clears stale metadata without closing Spotify.");
        options = options with { Enabled = true }; client.Failure = new SpotifyApiException("forbidden", HttpStatusCode.Forbidden);
        await monitor.PollAsync(now.AddMinutes(15), default);
        Check(monitor.Current.Connection == "AuthorizationRequired" && monitor.Current.NextCheckUtc >= now.AddMinutes(30),
            "Revoked or unavailable authorization backs off for at least fifteen minutes.");
        client.Failure = new OperationCanceledException();
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        try { await monitor.PollAsync(now.AddMinutes(31), cancelled.Token); throw new Exception("Cancellation ignored."); }
        catch (OperationCanceledException) { Check(true, "Monitoring honors shutdown cancellation."); }
    }

    internal static async Task Live()
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(8) };
        var client = new SpotifyPlaybackClient(http, new(SpotifyAuthorizationStore.DefaultPath));
        var playback = await client.ReadAsync(default);
        Console.WriteLine(JsonSerializer.Serialize(playback));
        Check(playback is not null, "Live Spotify account playback lookup succeeded without changing playback or showing UI.");
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private sealed class Handler : HttpMessageHandler
    {
        internal Queue<Func<HttpRequestMessage, HttpResponseMessage>> Replies = new();
        internal int Calls;
        internal string? Bearer;
        internal List<string> Methods = [], Addresses = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++; Methods.Add(request.Method.Method); Addresses.Add(request.RequestUri!.AbsoluteUri);
            if (request.Headers.Authorization is { } auth) Bearer = auth.Parameter;
            return Task.FromResult(Replies.Dequeue()(request));
        }
    }
    private sealed class Client : ISpotifyPlaybackClient
    {
        internal SpotifyPlayback? Playback;
        internal Exception? Failure;
        internal int Calls;
        public Task<SpotifyPlayback?> ReadAsync(CancellationToken cancellation) { Calls++; return Failure is null ? Task.FromResult(Playback) : Task.FromException<SpotifyPlayback?>(Failure); }
    }
    private sealed class Application : ISpotifyApplication
    {
        internal int[] Ids = [];
        public int[] ProcessIds() => Ids;
    }
    private sealed class BlockingClient : ISpotifyPlaybackClient
    {
        internal TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Cancelled;
        public async Task<SpotifyPlayback?> ReadAsync(CancellationToken cancellation)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellation); return null; }
            catch (OperationCanceledException) { Cancelled = true; throw; }
        }
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); Console.WriteLine("PASS " + message); }
}
