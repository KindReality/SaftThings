using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Experience;

// Compatible with Development/Connect-Spotify.ps1. Never serialize this record
// into telemetry, shared configuration or deployment packages.
internal sealed record SpotifyAuthorization(string ClientId, string AccessToken, string? RefreshToken, DateTimeOffset ExpiresUtc, string? Scope);

internal sealed class SpotifyAuthorizationStore(string path)
{
    internal static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SaftThings", "Spotify", "authorization.dat");
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    internal async Task<SpotifyAuthorization?> ReadAsync(CancellationToken cancellation)
    {
        if (!File.Exists(path)) return null;
        var encrypted = await File.ReadAllBytesAsync(path, cancellation).ConfigureAwait(false);
        var plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        try
        {
            var session = JsonSerializer.Deserialize<SpotifyAuthorization>(plain, Json);
            if (session is null || session.ClientId is not { Length: 32 } || !session.ClientId.All(Uri.IsHexDigit) || string.IsNullOrWhiteSpace(session.AccessToken))
                throw new InvalidDataException("Spotify authorization is invalid. Reconnect the account.");
            return session;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal async Task SaveAsync(SpotifyAuthorization session, CancellationToken cancellation)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(session, Json);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, encrypted, cancellation).ConfigureAwait(false);
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
