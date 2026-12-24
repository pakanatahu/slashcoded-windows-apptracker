using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text;

namespace Slashcoded.DesktopObserver;

internal sealed class PairingPendingException : Exception;

// Serialized by TrustedUploadClient. Only the comparison dialog runs outside a queue heartbeat.
internal sealed class ObserverPairing(Func<string, Task<bool>> confirm, Func<DateTimeOffset> now)
{
    private sealed record Scope(string ClientId, string ClientType, string MachineId, string DisplayName);
    private sealed record Ticket(string Code, string Proof, int ExpiresInSeconds);
    private sealed record Registration(string SourceId, string Secret);
    private sealed record Pending(Scope Scope, Ticket Ticket, DateTimeOffset Expires, Task<bool> Decision);

    private Pending? pending;
    private DateTimeOffset retryAfter;
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(5);

    public static ObserverPairing Native() => new(ShowCode, () => DateTimeOffset.UtcNow);

    public async Task<TrustedSourceCredentials> EnrollAsync(HttpClient client, string origin,
        Func<string> machineId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (pending is null)
        {
            var started = now();
            if (started < retryAfter) throw new PairingPendingException();
            retryAfter = started + Cooldown;
            var scope = new Scope("desktop-observer", "desktop", machineId(), "Windows App Observer");
            using var response = await client.PostAsJsonAsync(origin + "/api/security/sources/pairing", scope, token);
            response.EnsureSuccessStatusCode();
            var ticket = await response.Content.ReadFromJsonAsync<Ticket>(cancellationToken: token);
            if (ticket is not { Code.Length: 16, ExpiresInSeconds: > 0 and <= 120 } ||
                !ticket.Code.All(char.IsAsciiHexDigitUpper) || !ValidSecret(ticket.Proof))
                throw new InvalidDataException("Invalid pairing response.");
            token.ThrowIfCancellationRequested();
            pending = new(scope, ticket, started.AddSeconds(ticket.ExpiresInSeconds), confirm(ticket.Code));
        }

        // Never block observation while the user reviews the native tray request.
        if (!pending.Decision.IsCompleted) throw new PairingPendingException();
        var claim = pending;
        pending = null;
        retryAfter = now() + Cooldown;
        if (!await claim.Decision || now() >= claim.Expires) throw new PairingPendingException();

        using var request = new HttpRequestMessage(HttpMethod.Post, origin + "/api/security/sources/register")
        {
            Content = JsonContent.Create(claim.Scope)
        };
        request.Headers.Add("X-Sc-Pairing-Code", claim.Ticket.Code);
        request.Headers.Add("X-Sc-Pairing-Proof", claim.Ticket.Proof);
        using var result = await client.SendAsync(request, token);
        result.EnsureSuccessStatusCode();
        var value = await result.Content.ReadFromJsonAsync<Registration>(cancellationToken: token);
        if (value is not { SourceId.Length: 36 } || !value.SourceId.StartsWith("src_", StringComparison.Ordinal)
            || !Guid.TryParseExact(value.SourceId[4..], "N", out _) || !ValidSecret(value.Secret))
            throw new InvalidDataException("Invalid observer registration.");
        retryAfter = default;
        return new(value.SourceId, Encoding.UTF8.GetBytes(value.Secret));
    }

    private static bool ValidSecret(string? value) => value is { Length: 44 } &&
        Convert.TryFromBase64String(value, stackalloc byte[32], out var length) && length == 32;

    private static Task<bool> ShowCode(string code) => Task.Run(() =>
    {
        if (!Environment.UserInteractive) return false;
        const uint okCancelDefaultCancel = 0x101;
        return MessageBoxW(IntPtr.Zero,
            $"Uploads are paused. Your pending activity stays on this computer.\n\n" +
            "In the Slashcoded tray menu, choose Review observer pairing requests. " +
            $"Compare the entire code for desktop-observer / desktop.\n\n{code}\n\n" +
            "If it matches, choose Pair in the tray, then OK here within two minutes. " +
            "Otherwise choose Cancel. The observer can ask again in five minutes.",
            "Pair Windows App Observer", okCancelDefaultCancel) == 1;
    });

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
