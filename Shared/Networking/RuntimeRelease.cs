using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using PhotoBooth.Updates;

namespace PhotoBooth.Networking;

// Capture the running assembly and its local package once. The published source,
// GitHub, and other machines are deliberately not consulted by this endpoint.
internal sealed record RuntimeRelease(string Application, string Hostname, string? InformationalVersion,
    string? Commit, string? ManifestSha256, int ProcessId, DateTimeOffset? ProcessStartedUtc)
{
    internal const string Route = "/release";
    private static readonly Lazy<byte[]> Local = new(() => JsonSerializer.SerializeToUtf8Bytes(
        Capture(typeof(RuntimeRelease).Assembly, AppContext.BaseDirectory), new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    internal static void Publish(SnapshotHttpServer server)
    {
        var bytes = Local.Value;
        server.Publish(bytes, Convert.ToHexString(SHA256.HashData(bytes)), Route);
    }

    internal static RuntimeRelease Capture(Assembly assembly, string directory)
    {
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        string? manifestHash = null;
        try { manifestHash = BuildUpdatePackage.Hash(Path.Combine(directory, BuildUpdatePackage.ManifestName)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        DateTimeOffset? startedUtc = null;
        using var process = Process.GetCurrentProcess();
        try { startedUtc = process.StartTime.ToUniversalTime(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }

        return new(assembly.GetName().Name ?? "Unknown", Environment.MachineName, version,
            SourceCommit(version), manifestHash, Environment.ProcessId, startedUtc);
    }

    internal static string? SourceCommit(string? informationalVersion)
    {
        if (informationalVersion is null) return null;
        var separator = informationalVersion.LastIndexOf('+');
        if (separator < 0) return null;
        var commit = informationalVersion[(separator + 1)..];
        return commit.Length is 40 or 64 && commit.All(Uri.IsHexDigit) ? commit.ToLowerInvariant() : null;
    }
}
