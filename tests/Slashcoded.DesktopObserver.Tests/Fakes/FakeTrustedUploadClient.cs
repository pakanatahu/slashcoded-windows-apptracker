namespace Slashcoded.DesktopObserver.Tests.Fakes;

using Slashcoded.DesktopObserver;

public sealed class FakeTrustedUploadClient : ITrustedUploadClient
{
    public List<object> Payloads { get; } = [];
    public bool Offline;

    public Task PostSignedJsonAsync(HttpMethod method, string path, object payload, CancellationToken cancellationToken)
    {
        if (Offline) throw new HttpRequestException();
        Payloads.Add(payload);
        return Task.CompletedTask;
    }
}
