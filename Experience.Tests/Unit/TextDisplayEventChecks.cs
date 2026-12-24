using System.Text.Json;
using Experience;
using PhotoBooth.Networking;

internal static class TextDisplayEventChecks
{
    internal static void Run()
    {
        var plain = JsonSerializer.SerializeToElement(new { input = "text", @event = "text.display", value = "Beyoncé & friends\r\nSecond line" });
        var text = TextDisplayEvent.Parse(plain);
        Check(text.Value == "Beyoncé & friends\nSecond line" && text.DurationSeconds == 10 && text.DisplayName is null && text.FollowUp is null,
            "Plain text preserves Unicode and hard line breaks and has a default lifetime.");

        const string key = "0123456789abcdef0123456789abcdef";
        var sequence = new
        {
            input = "text", @event = "text.display", value = "Trivia question?", durationSeconds = 12.5,
            displayName = "Center", trackKey = key, followUp = new { value = "Answer", durationSeconds = 8 }
        };
        var bytes = BroadcastEnvelope.Create(new ExperienceOptions { DeviceName = "ALPHA" }, "event", "BETA", sequence, priority: CommandPriority.Low);
        var envelope = BroadcastEnvelope.Parse(bytes);
        text = TextDisplayEvent.Parse(envelope.Body);
        Check(envelope.Targets("BETA") && !envelope.Targets("ALPHA") && envelope.Priority == CommandPriority.Low &&
            text.DisplayName == "Center" && text.DurationSeconds == 12.5 && text.TrackKey == key &&
            text.FollowUp == new TextDisplayFollowUp("Answer", 8), "Targeted event carries one guarded question and answer sequence.");

        foreach (var faulty in new[]
        {
            """{"input":"motion","event":"text.display","value":"hello"}""",
            """{"input":"text","event":"text.display","value":"  "}""",
            """{"input":"text","event":"text.display","value":"not\u0000text"}""",
            """{"input":"text","event":"text.display","value":"hello","durationSeconds":0}""",
            """{"input":"text","event":"text.display","value":"hello","durationSeconds":121}""",
            """{"input":"text","event":"text.display","value":"hello","durationSeconds":"2"}""",
            """{"input":"text","event":"text.display","value":"hello","trackKey":"track"}""",
            """{"input":"text","event":"text.display","value":"hello","followUp":{"value":"answer","durationSeconds":0}}"""
        })
        {
            using var body = JsonDocument.Parse(faulty);
            Reject(body.RootElement);
        }
        Reject(JsonSerializer.SerializeToElement(new { input = "text", @event = "text.display", value = new string('x', 321) }));
        Reject(JsonSerializer.SerializeToElement(new { input = "text", @event = "text.display", value = string.Join('\n', Enumerable.Repeat("line", 9)) }));
        Console.WriteLine("PASS Text display validates plain multiline text, duration, display targets, follow-up and track guards.");
    }

    private static void Reject(JsonElement payload)
    {
        try { TextDisplayEvent.Parse(payload); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("Invalid text event was accepted.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
