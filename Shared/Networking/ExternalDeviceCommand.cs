using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhotoBooth.Networking;

public sealed record ExternalDeviceOptions
{
    public string Name { get; init; } = "matrix";
    public string Type { get; init; } = "mtVikiHdmiMatrix";
    public string Port { get; init; } = "";
    public bool Enabled { get; init; } = true;

    public static void Validate(ExternalDeviceOptions[]? devices)
    {
        if (devices is null || devices.Length > 32) throw new ArgumentException("ExternalDevices must contain at most 32 devices.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ports = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in devices)
        {
            if (device is null) throw new ArgumentException("ExternalDevices cannot contain null entries.");
            BroadcastOptions.ValidateName(device.Name, "external device name", false);
            if (device.Name != device.Name.Trim() || !names.Add(device.Name) || device.Type != "mtVikiHdmiMatrix" ||
                !Regex.IsMatch(device.Port ?? "", @"^COM[1-9][0-9]{0,3}$", RegexOptions.IgnoreCase) || !ports.Add(device.Port!))
                throw new ArgumentException("External devices require unique names and COM ports, and type mtVikiHdmiMatrix.");
        }
    }
}

public sealed record ExternalDeviceCapability
{
    public string Name { get; init; } = "";
    public string Type { get; init; } = "mtVikiHdmiMatrix";
    public bool Available { get; init; }
    public int Inputs { get; init; } = 4;
    public int Outputs { get; init; } = 4;
    public string[] Commands { get; init; } = ["route", "status"];
}

internal sealed record MatrixRoute(int Output, int Input);
internal sealed record ExternalDeviceCommand(string Peripheral, string Command, MatrixRoute[] Routes)
{
    internal static bool IsDevice(JsonElement body) => body.ValueKind == JsonValueKind.Object &&
        Text(body, "experience")?.Equals("device", StringComparison.OrdinalIgnoreCase) == true;

    internal static void Validate(JsonElement body, string? destination, string transport = "udp", string type = "command")
    {
        BroadcastOptions.ValidateName(destination ?? "", "Experience device", false);
        if (transport != "udp" || type != "command") throw new ArgumentException("External device commands use UDP and target a named Experience device.");
        _ = Parse(body);
    }

    internal static ExternalDeviceCommand Parse(JsonElement body)
    {
        if (!IsDevice(body)) throw new ArgumentException("Expected experience: device.");
        var name = Text(body, "peripheral") ?? "";
        BroadcastOptions.ValidateName(name, "peripheral", false);
        var action = Text(body, "command")?.ToLowerInvariant();
        if (action is not ("route" or "status")) throw new ArgumentException("External device commands support route and status.");
        foreach (var field in new[] { "roles", "loop", "value", "screen", "displayName", "audioDevice", "audioDevices" })
            if (Field(body, field).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                throw new ArgumentException("External device commands use peripheral and routes, not media targets or playback options.");
        var node = Field(body, "routes");
        if (action == "status")
        {
            if (node.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) throw new ArgumentException("Status does not accept routes.");
            return new(name, action, []);
        }
        if (node.ValueKind != JsonValueKind.Array || node.GetArrayLength() is < 1 or > 4) throw new ArgumentException("Choose between one and four routes.");
        var outputs = new HashSet<int>();
        var routes = new List<MatrixRoute>();
        foreach (var route in node.EnumerateArray())
        {
            if (route.ValueKind != JsonValueKind.Object || !Integer(Field(route, "output"), out var output) ||
                !Integer(Field(route, "input"), out var input) || input is < 1 or > 4 || output is < 1 or > 4 || !outputs.Add(output))
                throw new ArgumentException("Routes require unique outputs and input/output numbers from 1 to 4.");
            routes.Add(new(output, input));
        }
        return new(name, action, routes.ToArray());
    }

    private static JsonElement Field(JsonElement body, string name) => body.EnumerateObject().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
    private static string? Text(JsonElement body, string name) => Field(body, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static bool Integer(JsonElement value, out int number)
    {
        number = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number);
    }
}
