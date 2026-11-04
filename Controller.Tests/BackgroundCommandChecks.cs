using System.Text.Json;
using Controller.Application;
using Controller.Configuration;
using Controller.Scheduling;
using Controller.Windows;

internal static class BackgroundCommandChecks
{
    internal static void Run()
    {
        var options = new ControllerOptions { DeviceName = "background-test", Build = new("Development", 1000) };
        PlaylistCommand Command(object body) => new() { Device = "*", Payload = JsonSerializer.SerializeToElement(body) };
        var commands = new[] {
            Command(new { experience = "youtube", command = "play", value = "https://youtu.be/L3Dp4oGkn3k", displayName = "*", loop = true, mute = true, volume = 20 }),
            Command(new { experience = "youtube", command = "stop", displayName = "*" }),
            Command(new { experience = "youtube", command = "pause", displayName = "*" }),
            Command(new { experience = "youtube", command = "resume", displayName = "*" }),
            Command(new { experience = "youtube", command = "restart", displayName = "*" }),
            Command(new { experience = "background", command = "fadeOut", displayName = "*", durationSeconds = .375 }),
            Command(new { experience = "background", command = "fadeIn", displayName = "*", durationSeconds = 0 }) };
        foreach (var command in commands)
        {
            PinnedActionOptions.ValidateCommand(command, options);
            using var editor = new PlaylistCommandEditor(command, ShowConfiguration.From(options), options, [], [], () => { });
            var read = editor.Read(); PinnedActionOptions.ValidateCommand(read, options);
            Check(ControllerOptions.Text(read.Payload, "experience") == ControllerOptions.Text(command.Payload, "experience") && ControllerOptions.Text(read.Payload, "command") == ControllerOptions.Text(command.Payload, "command"), "Controller editor preserves the background command kind.");
            Check(ControllerOptions.Text(read.Payload, "displayName") == "*", "Controller background commands retain display targeting.");
        }
        Check(VideoCommand.IsLoop(commands[0]) && !VideoCommand.IsLoop(commands[1]), "Only looping YouTube play commands join periodic loop announcements.");
        foreach (var command in new[] { Command(new { experience = "youtube", value = "invalid" }), Command(new { experience = "youtube", value = "L3Dp4oGkn3k", roles = "Front" }), Command(new { experience = "background", command = "fadeOut", durationSeconds = -1 }) })
        {
            try { PinnedActionOptions.ValidateCommand(command, options); } catch (ArgumentException) { continue; }
            throw new Exception("An invalid background command was accepted.");
        }
        Console.WriteLine("PASS invalid URL, background role targeting and negative fade duration rejected.");
    }
    private static void Check(bool condition, string text) { if (!condition) throw new Exception(text); Console.WriteLine("PASS " + text); }
}
