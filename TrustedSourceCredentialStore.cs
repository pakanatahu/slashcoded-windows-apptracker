using System.Security.Cryptography;
using System.Text.Json;

namespace Slashcoded.DesktopObserver;

public sealed class TrustedSourceCredentialStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _credentialFilePath;
    private readonly ILogger<TrustedSourceCredentialStore> _logger;

    public TrustedSourceCredentialStore(ILogger<TrustedSourceCredentialStore> logger)
        : this(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Slashcoded",
                "DesktopObserver",
                "trusted-source.json"),
            logger)
    {
    }

    internal TrustedSourceCredentialStore(string credentialFilePath, ILogger<TrustedSourceCredentialStore> logger)
    {
        _logger = logger;
        _credentialFilePath = credentialFilePath;
    }

    public async Task<TrustedSourceCredentials?> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_credentialFilePath))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(_credentialFilePath);
            var persisted = await JsonSerializer.DeserializeAsync<PersistedCredentials>(stream, JsonOptions, cancellationToken);
            if (persisted is null || string.IsNullOrWhiteSpace(persisted.SourceId) || string.IsNullOrWhiteSpace(persisted.ProtectedSecret))
            {
                return null;
            }

            var protectedBytes = Convert.FromBase64String(persisted.ProtectedSecret);
            var secretBytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            if (secretBytes.Length == 0)
            {
                return null;
            }

            return new TrustedSourceCredentials(persisted.SourceId, secretBytes);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            _logger.LogWarning("Stored credential is unreadable. Native pairing is required.");
            return null;
        }
    }

    public async Task SaveAsync(TrustedSourceCredentials credentials, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(_credentialFilePath)!);
        var protectedSecret = ProtectedData.Protect(credentials.Secret, null, DataProtectionScope.CurrentUser);
        var persisted = new PersistedCredentials(
            credentials.SourceId,
            Convert.ToBase64String(protectedSecret));

        var temporary = _credentialFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var created = false;
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                await JsonSerializer.SerializeAsync(stream, persisted, JsonOptions, cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, _credentialFilePath, overwrite: true);
            created = false;
        }
        finally
        {
            if (created) File.Delete(temporary);
        }
    }

    public Task ClearAsync()
    {
        try
        {
            if (File.Exists(_credentialFilePath))
            {
                File.Delete(_credentialFilePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to clear trusted source credentials");
        }

        return Task.CompletedTask;
    }

    private sealed record PersistedCredentials(string SourceId, string ProtectedSecret);
}

public sealed record TrustedSourceCredentials(string SourceId, byte[] Secret);
