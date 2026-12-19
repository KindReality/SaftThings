using System.IO;
using System.Text.Json;

namespace PhotoBooth.Configuration;

// Both processes read the same local configuration. Discovery must never toggle DTR on an owned port.
internal sealed class ExperienceSerialReservations(Func<string>? path = null)
{
    private bool _readPreviously;
    internal IReadOnlySet<string> Read()
    {
        var file = path?.Invoke() ?? MachineConfigurationFiles.Local("Experience");
        byte[] bytes;
        try { bytes = File.ReadAllBytes(file); }
        catch (Exception ex) when (!_readPreviously && ex is FileNotFoundException or DirectoryNotFoundException)
        { return new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
        using var json = JsonDocument.Parse(bytes);
        var field = json.RootElement.EnumerateObject().FirstOrDefault(p => p.Name.Equals("ExternalDevices", StringComparison.OrdinalIgnoreCase)).Value;
        if (field.ValueKind == JsonValueKind.Undefined) { _readPreviously = true; return new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
        var devices = field.Deserialize<PhotoBooth.Networking.ExternalDeviceOptions[]>(PhotoBooth.Networking.ExperienceInventory.Json);
        PhotoBooth.Networking.ExternalDeviceOptions.Validate(devices);
        _readPreviously = true;
        // Disabled entries remain reserved until removed explicitly.
        return devices!.Select(d => d.Port).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
