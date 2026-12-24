namespace Slashcoded.DesktopObserver.Tests;

using System.Net;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Slashcoded.DesktopObserver;
using Xunit;

public sealed class TrustedUploadClientTests : IDisposable
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task RejectionKeepsCredentialAndDoesNotRetryRegistration(HttpStatusCode status)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var handler = new RejectHandler(status);
            var store = new TrustedSourceCredentialStore(Path.Combine(root.FullName, "test.json"),
                NullLogger<TrustedSourceCredentialStore>.Instance);
            await store.SaveAsync(new("previous", "fixture"u8.ToArray()), default);
            var client = new TrustedUploadClient(new StaticHttpClientFactory(new HttpClient(handler)),
                store, Options.Create(new ObserverOptions()), NullLogger<TrustedUploadClient>.Instance)
                { MachineId = () => "synthetic" };
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                client.PostSignedJsonAsync(HttpMethod.Post, "/api/upload", new { ok = true }, default));
            Assert.Equal("previous", (await store.LoadAsync(default))?.SourceId);
            Assert.Equal(1, handler.Attempts);
        }
        finally { root.Delete(true); }
    }

    private sealed class RejectHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public int Attempts;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Attempts++;
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    [Fact]
    public async Task CancelledReplacementCannotTruncatePreviousCredentials()
    {
        await Store().SaveAsync(new("previous", "fixture"u8.ToArray()), default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Store().SaveAsync(new("new", "replacement"u8.ToArray()), new CancellationToken(true)));
        Assert.Equal("previous", (await Store().LoadAsync(default))?.SourceId);
        Assert.Single(root.GetFiles());
    }

    [Fact]
    public async Task UnreadableCredentialIsPreservedUntilApprovedReplacement()
    {
        var path = Path.Combine(root.FullName, "fixture.json");
        var fixture = """{"sourceId":"previous","protectedSecret":"AQID"}""";
        await File.WriteAllTextAsync(path, fixture);
        Assert.Null(await Store().LoadAsync(default));
        Assert.Equal(fixture, await File.ReadAllTextAsync(path));
    }

    private static readonly string Owner = new('A', 64);
    private static readonly string Proof = Convert.ToBase64String(new byte[32]);
    private const string Code = "0123456789ABCDEF";
    private readonly Fakes.FakeClock clock = new(DateTimeOffset.UnixEpoch);
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    public void Dispose() => root.Delete(true);

    private TrustedSourceCredentialStore Store() => new(Path.Combine(root.FullName, "fixture.json"),
        NullLogger<TrustedSourceCredentialStore>.Instance);

    private TrustedUploadClient Open(Receiver receiver, Func<string, Task<bool>> confirm,
        string url = "http://127.0.0.1:5292") =>
        new(new StaticHttpClientFactory(new HttpClient(receiver)), Store(),
            Options.Create(new ObserverOptions { ApiBaseUrl = url }), NullLogger<TrustedUploadClient>.Instance)
        {
            MachineId = () => "synthetic",
            Pairing = new ObserverPairing(confirm, () => clock.Now)
        };

    private static Task<bool> Compare(string code)
    {
        Assert.Equal(Code, code);
        return Task.FromResult(true);
    }

    private static ObserverUploadRequest Activity() => ObserverEventBuilder.Build(
        new("tool", null, DateTimeOffset.UnixEpoch), DateTimeOffset.UnixEpoch,
        DateTimeOffset.UnixEpoch.AddSeconds(1), HostTrackingConfig.Default)! with { ObserverProfile = Owner };

    private UploadQueue Queue(TrustedUploadClient client) =>
        new(root.FullName, client, clock, NullLogger<UploadQueue>.Instance);

    private static readonly DesktopAppPolicy Policy = DesktopAppPolicy.FromResponse(true, false,
        [new("tool", null, true, false)], null, null, Owner);

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task RejectedQueueSurvivesRestartAndNativeReview(HttpStatusCode status)
    {
        await Store().SaveAsync(new("previous", "fixture"u8.ToArray()), default);
        var receiver = new Receiver { RejectPrevious = status };
        var first = Queue(Open(receiver, Compare));
        Assert.True(first.Enqueue(Activity()));
        await first.DrainAsync(Policy, default);
        Assert.Single(root.GetFiles("*.pending"));
        Assert.Equal("previous", (await Store().LoadAsync(default))?.SourceId);
        Assert.Equal(0, receiver.Starts);

        var decision = new TaskCompletionSource<bool>();
        string? visible = null;
        var restarted = Queue(Open(receiver, code => { visible = code; return decision.Task; }));
        await restarted.DrainAsync(Policy, default);
        clock.Advance(TimeSpan.FromSeconds(6));
        await restarted.DrainAsync(Policy, default);
        Assert.Equal(Code, visible);
        Assert.Equal(0, receiver.Claims);
        Assert.Single(root.GetFiles("*.pending"));
        decision.SetResult(true);
        clock.Advance(TimeSpan.FromSeconds(6));
        await restarted.DrainAsync(DesktopAppPolicy.FromResponse(false, false, [], [], null, Owner), default);
        Assert.Equal(0, receiver.Claims);
        await restarted.DrainAsync(Policy, default);
        Assert.Empty(root.GetFiles("*.pending"));
        Assert.Equal(1, receiver.Claims);
        Assert.Equal(1, receiver.Starts);
        Assert.Equal(3, receiver.Uploads.Count);
        Assert.Single(receiver.Uploads.Distinct());
        Assert.Equal(Receiver.NewId, (await Store().LoadAsync(default))?.SourceId);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("denied")]
    [InlineData("cancelled")]
    [InlineData("invalid")]
    [InlineData("receiver-restart")]
    public async Task NeverFallsBackToUnsignedOrRepeatsAClaim(string outcome)
    {
        var receiver = new Receiver { Approve = outcome != "denied", Malformed = outcome == "invalid" };
        var decision = new TaskCompletionSource<bool>();
        var queue = Queue(Open(receiver, _ => decision.Task));
        Assert.True(queue.Enqueue(Activity()));
        await queue.DrainAsync(Policy, default);
        decision.SetResult(outcome != "cancelled");
        if (outcome == "receiver-restart") receiver.Approve = false;
        clock.Advance(TimeSpan.FromSeconds(outcome == "expired" ? 121 : 6));
        await queue.DrainAsync(Policy, default);
        clock.Advance(TimeSpan.FromSeconds(20));
        await queue.DrainAsync(Policy, default);
        Assert.Equal(1, receiver.Starts);
        Assert.Equal(outcome is "denied" or "receiver-restart" ? 1 : 0, receiver.Claims);
        Assert.Single(root.GetFiles("*.pending"));
        Assert.Null(await Store().LoadAsync(default));
        Assert.Empty(receiver.Uploads);
    }

    [Fact]
    public async Task FreshEnrollmentChecksProfileAgainAndReusesApprovedCredentialOnRestart()
    {
        var receiver = new Receiver { Profile = new string('B', 64) };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Open(receiver, Compare).PostSignedJsonAsync(HttpMethod.Post, "/api/upload", Activity(), default));
        Assert.Empty(receiver.Uploads);
        receiver.Profile = Owner;
        await Open(receiver, _ => throw new Exception("unexpected prompt"))
            .PostSignedJsonAsync(HttpMethod.Post, "/api/upload", Activity(), default);
        Assert.Single(receiver.Uploads);
        Assert.Equal(1, receiver.Claims);
        Assert.Equal(1, receiver.Starts);
    }

    [Fact]
    public async Task PairingNeverLeavesLoopback()
    {
        var receiver = new Receiver();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Open(receiver, Compare, "https://example.invalid").PostSignedJsonAsync(HttpMethod.Post,
                "/api/upload", Activity(), default));
        Assert.Equal(0, receiver.Starts);
    }

    private sealed class StaticHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class Receiver : HttpMessageHandler
    {
        public const string NewId = "src_12345678901234567890123456789012";
        public string Profile = Owner;
        public bool Approve = true;
        public bool Malformed;
        public HttpStatusCode? RejectPrevious;
        public int Starts, Claims;
        public readonly List<string> Uploads = [];
        private string? scope;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path != "/api/security/sources/register")
            {
                Assert.False(request.Headers.Contains("X-Sc-Pairing-Proof"));
                Assert.False(request.Headers.Contains("X-Sc-Pairing-Code"));
            }
            if (path == "/api/desktop/apps/policy")
                return Json(new { observerProfile = Profile, measureEnabled = true, allowedApps = new[] { new { processName = "tool.exe" } } });
            var body = await request.Content!.ReadAsStringAsync(token);
            Assert.DoesNotContain(Proof, body);
            if (path == "/api/security/sources/pairing")
            {
                Starts++;
                scope = body;
                using var doc = JsonDocument.Parse(body);
                Assert.Equal("desktop-observer", doc.RootElement.GetProperty("clientId").GetString());
                Assert.Equal("desktop", doc.RootElement.GetProperty("clientType").GetString());
                Assert.Equal("Windows App Observer", doc.RootElement.GetProperty("displayName").GetString());
                return Json(new { code = Code, proof = Malformed ? "invalid" : Proof, expiresInSeconds = 120 });
            }
            if (path == "/api/security/sources/register")
            {
                Claims++;
                Assert.Equal(scope, body);
                Assert.Equal(Code, request.Headers.GetValues("X-Sc-Pairing-Code").Single());
                Assert.Equal(Proof, request.Headers.GetValues("X-Sc-Pairing-Proof").Single());
                return Approve ? Json(new { sourceId = NewId, secret = Convert.ToBase64String(new byte[32]) })
                    : new(HttpStatusCode.Forbidden);
            }
            Assert.Equal("/api/upload", path);
            foreach (var header in new[] { "X-Sc-Signature", "X-Sc-Timestamp", "X-Sc-Nonce" })
                Assert.NotEmpty(request.Headers.GetValues(header).Single());
            var id = request.Headers.GetValues("X-Sc-Source-Id").Single();
            var secret = id == "previous" ? "fixture" : Convert.ToBase64String(new byte[32]);
            var timestamp = request.Headers.GetValues("X-Sc-Timestamp").Single();
            var nonce = request.Headers.GetValues("X-Sc-Nonce").Single();
            var digest = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
            var signed = string.Join("\n", request.Method.Method, path, timestamp, nonce, digest);
            var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(signed));
            Assert.Equal(Convert.ToBase64String(expected), request.Headers.GetValues("X-Sc-Signature").Single());
            Uploads.Add(body);
            if (id == "previous" && RejectPrevious is { } status) return new(status);
            Assert.Equal(NewId, id);
            return new(HttpStatusCode.OK);
        }

        private static HttpResponseMessage Json(object body) =>
            new(HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(body) };
    }
}
