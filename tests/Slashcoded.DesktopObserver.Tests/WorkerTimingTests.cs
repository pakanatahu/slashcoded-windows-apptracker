namespace Slashcoded.DesktopObserver.Tests;

using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Slashcoded.DesktopObserver;
using Slashcoded.DesktopObserver.Tests.Fakes;
using Xunit;

public sealed class WorkerTimingTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public async Task SwitchDuringOpenIntervalCannotAssignThatIntervalToEitherProfile()
    {
        var fixture = CreateFixture(HostTrackingConfig.Default);
        fixture.Monitor.Current = Sample(fixture.Clock.Now);
        await fixture.Worker.TickAsync(default);
        fixture.Clock.Advance(TimeSpan.FromSeconds(5));
        fixture.PolicyHandler.Profile = new string('B', 64);
        fixture.Monitor.Current = Sample(fixture.Clock.Now, "msedge");
        await fixture.Worker.TickAsync(default);
        Assert.Empty(fixture.UploadClient.Payloads);
        await CreateFixture(HostTrackingConfig.Default).Worker.TickAsync(default);
        Assert.Empty(Directory.GetFiles(root, "*.pending"));
    }

    [Fact]
    public async Task RestartNeverRebindsPendingActivityToAnotherProfile()
    {
        var first = CreateFixture(HostTrackingConfig.Default);
        first.UploadClient.Offline = true;
        first.Monitor.Current = Sample(first.Clock.Now);
        await first.Worker.TickAsync(default);
        first.Clock.Advance(TimeSpan.FromSeconds(4));
        first.Monitor.Current = Sample(first.Clock.Now, "msedge");
        await first.Worker.TickAsync(default);
        Assert.Single(Directory.GetFiles(root, "*.pending"));
        foreach (var profile in new string?[] { new string('B', 64), null, "malformed" })
        {
            var other = CreateFixture(HostTrackingConfig.Default);
            other.PolicyHandler.Profile = profile;
            await other.Worker.TickAsync(default);
            Assert.Empty(other.UploadClient.Payloads);
            Assert.Single(Directory.GetFiles(root, "*.pending"));
        }
        var original = CreateFixture(HostTrackingConfig.Default);
        await original.Worker.TickAsync(default);
        Assert.Single(original.UploadClient.Payloads);
        Assert.Empty(Directory.GetFiles(root, "*.pending"));
    }

    [Fact]
    public async Task ExpiredPolicyBlocksPendingReplayUntilRefreshSucceeds()
    {
        const string allowed = """{"apps":[{"processName":"chrome.exe","isAllowed":true}]}""";
        var fixture = CreateFixture(HostTrackingConfig.Default, allowed, "invalid", allowed);
        await fixture.Worker.TickAsync(default);
        var queue = new UploadQueue(root, fixture.UploadClient, fixture.Clock, NullLogger<UploadQueue>.Instance);
        var now = fixture.Clock.Now;
        Assert.True(queue.Enqueue(ObserverEventBuilder.Build(Sample(now), now, now.AddSeconds(3), HostTrackingConfig.Default)!
            with { ObserverProfile = fixture.PolicyHandler.Profile }));
        fixture.Clock.Advance(TimeSpan.FromSeconds(61));
        await fixture.Worker.TickAsync(default);
        Assert.Empty(fixture.UploadClient.Payloads);
        fixture.Clock.Advance(TimeSpan.FromSeconds(11));
        await fixture.Worker.TickAsync(default);
        Assert.Single(fixture.UploadClient.Payloads);
    }

    [Fact]
    public async Task SingleForegroundAcrossMonitorsAndThreadSwitches_NeverOverlaps()
    {
        var fixture = CreateFixture(HostTrackingConfig.Default);
        var start = fixture.Clock.Now;
        async Task Tick(int seconds, int hwnd, int selection, string? repo)
        {
            fixture.Clock.Set(start.AddSeconds(seconds));
            fixture.Monitor.Current = Sample(fixture.Clock.Now) with
            {
                Window = hwnd, ProcessId = 42,
                Selection = repo == null ? null : new SelectedSession(hwnd, 42, selection, fixture.Clock.Now, repo)
            };
            await fixture.Worker.TickAsync(default);
        }
        await Tick(0, 100, 1, "example.org/team/a");
        await Tick(3, 100, 2, "example.org/team/b");
        await Tick(6, 200, 2, "example.org/team/b");
        await Tick(9, 200, 2, null);
        await Tick(12, 100, 1, null);
        var events = fixture.UploadClient.Payloads.Cast<ObserverUploadRequest>()
            .Select(r => r.Events.Single()).ToArray();
        Assert.Equal(new[] { "example.org/team/a", "example.org/team/b", "example.org/team/b", null },
            events.Select(e => e.Payload!.Repository));
        Assert.Equal("unmapped", events.Last().Payload!.Focus);
        for (int i = 0; i < events.Length; i++)
        {
            Assert.Equal(3000, events[i].DurationMs);
            Assert.Equal(start.AddSeconds(3 * (i + 1)), DateTimeOffset.Parse(events[i].OccurredAt));
        }
    }

    [Fact]
    public async Task MissingForegroundAndLockStopAccrualUntilNewSample()
    {
        var fixture = CreateFixture(HostTrackingConfig.Default);
        fixture.Monitor.Current = Sample(fixture.Clock.Now);
        await fixture.Worker.TickAsync(default);
        fixture.Clock.Advance(TimeSpan.FromSeconds(4));
        fixture.Monitor.Current = null;
        await fixture.Worker.TickAsync(default);
        fixture.Worker.SetLocked(true);
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        fixture.Monitor.Current = Sample(fixture.Clock.Now);
        await fixture.Worker.TickAsync(default);
        fixture.Worker.SetLocked(false);
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        fixture.Monitor.Current = Sample(fixture.Clock.Now);
        await fixture.Worker.TickAsync(default);
        Assert.Equal(4000, Assert.IsType<ObserverUploadRequest>(Assert.Single(fixture.UploadClient.Payloads)).Events[0].DurationMs);
    }

    [Fact]
    public async Task ContinuousFocus_EmitsSlicesNoLongerThanConfiguredSegmentDuration()
    {
        var fixture = CreateFixture(new HostTrackingConfig(15, 300, "v1", DateTimeOffset.Parse("2026-04-14T00:00:00Z")));

        fixture.Monitor.Current = Sample(fixture.Clock.Now);
        await fixture.Worker.TickAsync(CancellationToken.None);

        fixture.Clock.Advance(TimeSpan.FromSeconds(15));
        fixture.Monitor.Current = Sample(fixture.Clock.Now);
        await fixture.Worker.TickAsync(CancellationToken.None);

        var upload = Assert.Single(fixture.UploadClient.Payloads);
        var request = Assert.IsType<ObserverUploadRequest>(upload);
        Assert.Equal(15_000, request.Events[0].DurationMs);
        Assert.Equal("v3", request.ContractVersion);
        Assert.Equal(15, request.Events[0].SegmentDurationSeconds);
        Assert.Equal("v1", request.Events[0].TrackerConfigVersion);
    }

    [Fact]
    public async Task ProcessChange_ClosesCurrentSegmentAndStartsNewSegment()
    {
        var fixture = CreateFixture(HostTrackingConfig.Default);

        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "chrome");
        await fixture.Worker.TickAsync(CancellationToken.None);

        fixture.Clock.Advance(TimeSpan.FromSeconds(5));
        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "msedge");
        await fixture.Worker.TickAsync(CancellationToken.None);

        var upload = Assert.Single(fixture.UploadClient.Payloads);
        var request = Assert.IsType<ObserverUploadRequest>(upload);
        Assert.Equal(5_000, request.Events[0].DurationMs);
        Assert.Equal("chrome.exe", request.Events[0].ProcessName);
    }

    [Fact]
    public async Task TitleOnlyChange_DoesNotCloseCurrentSegment()
    {
        var fixture = CreateFixture(HostTrackingConfig.Default);

        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "chrome");
        await fixture.Worker.TickAsync(CancellationToken.None);

        fixture.Clock.Advance(TimeSpan.FromSeconds(5));
        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "chrome");
        await fixture.Worker.TickAsync(CancellationToken.None);

        Assert.Empty(fixture.UploadClient.Payloads);
    }

    [Fact]
    public async Task IdleThreshold_StopsEmittingFocusedSlices()
    {
        var fixture = CreateFixture(new HostTrackingConfig(15, 5, "idle-v1", DateTimeOffset.Parse("2026-04-14T00:00:00Z")));

        fixture.Monitor.Current = Sample(fixture.Clock.Now);
        await fixture.Worker.TickAsync(CancellationToken.None);

        fixture.Clock.Advance(TimeSpan.FromSeconds(5));
        fixture.IdleMonitor.IdleDuration = TimeSpan.FromSeconds(5);
        fixture.Monitor.Current = Sample(fixture.Clock.Now);
        await fixture.Worker.TickAsync(CancellationToken.None);

        var upload = Assert.Single(fixture.UploadClient.Payloads);
        var request = Assert.IsType<ObserverUploadRequest>(upload);
        Assert.Equal(5_000, request.Events[0].DurationMs);
        Assert.Equal(5, request.Events[0].IdleThresholdSeconds);
    }

    [Fact]
    public async Task IdleReturn_StartsNewSegment_InsteadOfExtendingPreIdleSegment()
    {
        var fixture = CreateFixture(new HostTrackingConfig(15, 5, "idle-v1", DateTimeOffset.Parse("2026-04-14T00:00:00Z")));

        fixture.Monitor.Current = Sample(fixture.Clock.Now);
        await fixture.Worker.TickAsync(CancellationToken.None);

        fixture.Clock.Advance(TimeSpan.FromSeconds(5));
        fixture.IdleMonitor.IdleDuration = TimeSpan.FromSeconds(5);
        fixture.Monitor.Current = Sample(fixture.Clock.Now);
        await fixture.Worker.TickAsync(CancellationToken.None);

        fixture.Clock.Advance(TimeSpan.FromSeconds(5));
        fixture.IdleMonitor.IdleDuration = TimeSpan.Zero;
        fixture.Monitor.Current = Sample(fixture.Clock.Now);
        await fixture.Worker.TickAsync(CancellationToken.None);

        fixture.Clock.Advance(TimeSpan.FromSeconds(15));
        fixture.Monitor.Current = Sample(fixture.Clock.Now);
        await fixture.Worker.TickAsync(CancellationToken.None);

        Assert.Equal(2, fixture.UploadClient.Payloads.Count);
        var first = Assert.IsType<ObserverUploadRequest>(fixture.UploadClient.Payloads[0]).Events[0];
        var second = Assert.IsType<ObserverUploadRequest>(fixture.UploadClient.Payloads[1]).Events[0];
        Assert.Equal(5_000, first.DurationMs);
        Assert.Equal(15_000, second.DurationMs);
        Assert.True(DateTimeOffset.Parse(second.OccurredAt) > DateTimeOffset.Parse(first.OccurredAt));
    }

    [Fact]
    public async Task LongLoopGap_DoesNotBackfillOversizedSlice()
    {
        var fixture = CreateFixture(HostTrackingConfig.Default);

        fixture.Monitor.Current = Sample(fixture.Clock.Now);
        await fixture.Worker.TickAsync(CancellationToken.None);

        fixture.Clock.Advance(TimeSpan.FromMinutes(10));
        fixture.Monitor.Current = Sample(fixture.Clock.Now);
        await fixture.Worker.TickAsync(CancellationToken.None);

        Assert.Empty(fixture.UploadClient.Payloads);
    }

    [Fact]
    public async Task TickAsync_RefreshesConfigEveryFiveMinutes()
    {
        var fixture = CreateFixture(HostTrackingConfig.Default);

        fixture.Monitor.Current = Sample(fixture.Clock.Now);
        await fixture.Worker.TickAsync(CancellationToken.None);

        fixture.Clock.Advance(TimeSpan.FromMinutes(5));
        fixture.Monitor.Current = Sample(fixture.Clock.Now);
        await fixture.Worker.TickAsync(CancellationToken.None);

        Assert.Equal(1, fixture.ConfigProvider.InitializeCount);
        Assert.Equal(1, fixture.ConfigProvider.RefreshCount);
    }

    [Fact]
    public async Task UnallowedApp_DiscoversButDoesNotUpload()
    {
        var fixture = CreateFixture(HostTrackingConfig.Default, """{"apps":[{"processName":"chrome.exe","displayName":"Chrome","isAllowed":false,"isIgnored":false}]}""");

        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "chrome");
        await fixture.Worker.TickAsync(CancellationToken.None);
        fixture.Clock.Advance(TimeSpan.FromSeconds(15));
        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "chrome");
        await fixture.Worker.TickAsync(CancellationToken.None);

        Assert.Empty(fixture.UploadClient.Payloads);
    }

    [Fact]
    public async Task IgnoredApp_DoesNotUpload()
    {
        var fixture = CreateFixture(HostTrackingConfig.Default, """{"apps":[{"processName":"steam.exe","displayName":"Steam","isAllowed":false,"isIgnored":true}]}""");

        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "steam");
        await fixture.Worker.TickAsync(CancellationToken.None);
        fixture.Clock.Advance(TimeSpan.FromSeconds(15));
        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "steam");
        await fixture.Worker.TickAsync(CancellationToken.None);

        Assert.Empty(fixture.UploadClient.Payloads);
    }

    [Fact]
    public async Task UnknownApp_DiscoveryIsPostedOnFirstObservationWithoutWaitingForUploadSlice()
    {
        var fixture = CreateFixture(HostTrackingConfig.Default);

        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "notepad");
        await fixture.Worker.TickAsync(CancellationToken.None);

        Assert.Empty(fixture.UploadClient.Payloads);
        var discovery = Assert.Single(fixture.PolicyHandler.DiscoveryRequests);
        Assert.Equal("/api/desktop/apps/discover", discovery.Path);
        Assert.Contains("\"processName\":\"notepad.exe\"", discovery.Body);
    }

    [Fact]
    public async Task MeasureDisabled_DoesNotUploadAllowedAppActivity()
    {
        var fixture = CreateFixture(
            HostTrackingConfig.Default,
            """{"measureEnabled":false,"discoveryEnabled":true,"allowedApps":[{"processName":"chrome.exe","displayName":"Chrome"}],"ignoredApps":[]}""");

        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "chrome");
        await fixture.Worker.TickAsync(CancellationToken.None);
        fixture.Clock.Advance(TimeSpan.FromSeconds(15));
        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "chrome");
        await fixture.Worker.TickAsync(CancellationToken.None);

        Assert.Empty(fixture.UploadClient.Payloads);
    }

    [Fact]
    public async Task MeasureDisabled_DiscardsActiveSegmentWhenPolicyRefreshTurnsItOff()
    {
        var fixture = CreateFixture(
            HostTrackingConfig.Default,
            """{"measureEnabled":true,"discoveryEnabled":true,"allowedApps":[{"processName":"chrome.exe","displayName":"Chrome"}],"ignoredApps":[]}""",
            """{"measureEnabled":false,"discoveryEnabled":true,"allowedApps":[{"processName":"chrome.exe","displayName":"Chrome"}],"ignoredApps":[]}""");

        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "chrome");
        await fixture.Worker.TickAsync(CancellationToken.None);

        fixture.Clock.Advance(TimeSpan.FromSeconds(61));
        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "chrome");
        await fixture.Worker.TickAsync(CancellationToken.None);

        Assert.Empty(fixture.UploadClient.Payloads);
    }

    [Fact]
    public async Task MeasureReEnabled_AllowsFutureAllowedAppUploads()
    {
        var fixture = CreateFixture(
            HostTrackingConfig.Default,
            """{"measureEnabled":false,"discoveryEnabled":true,"allowedApps":[{"processName":"chrome.exe","displayName":"Chrome"}],"ignoredApps":[]}""",
            """{"measureEnabled":true,"discoveryEnabled":true,"allowedApps":[{"processName":"chrome.exe","displayName":"Chrome"}],"ignoredApps":[]}""");

        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "chrome");
        await fixture.Worker.TickAsync(CancellationToken.None);

        fixture.Clock.Advance(TimeSpan.FromSeconds(61));
        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "chrome");
        await fixture.Worker.TickAsync(CancellationToken.None);

        fixture.Clock.Advance(TimeSpan.FromSeconds(15));
        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "chrome");
        await fixture.Worker.TickAsync(CancellationToken.None);

        var upload = Assert.Single(fixture.UploadClient.Payloads);
        var request = Assert.IsType<ObserverUploadRequest>(upload);
        Assert.Equal(15_000, request.Events[0].DurationMs);
    }

    [Fact]
    public async Task DiscoveryDisabled_DoesNotPostUnknownAppDiscovery()
    {
        var fixture = CreateFixture(HostTrackingConfig.Default, """{"measureEnabled":true,"discoveryEnabled":false,"allowedApps":[],"ignoredApps":[]}""");

        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "notepad");
        await fixture.Worker.TickAsync(CancellationToken.None);

        Assert.Empty(fixture.PolicyHandler.DiscoveryRequests);
    }

    [Fact]
    public async Task MeasureDisabled_DoesNotPostUnknownAppDiscovery()
    {
        var fixture = CreateFixture(HostTrackingConfig.Default, """{"measureEnabled":false,"discoveryEnabled":true,"allowedApps":[],"ignoredApps":[]}""");

        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "notepad");
        await fixture.Worker.TickAsync(CancellationToken.None);

        Assert.Empty(fixture.PolicyHandler.DiscoveryRequests);
    }

    [Fact]
    public async Task DiscoveryDisabled_StillUploadsAllowedApps()
    {
        var fixture = CreateFixture(HostTrackingConfig.Default, """{"measureEnabled":true,"discoveryEnabled":false,"allowedApps":[{"processName":"chrome.exe","displayName":"Chrome"}],"ignoredApps":[]}""");

        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "chrome");
        await fixture.Worker.TickAsync(CancellationToken.None);
        fixture.Clock.Advance(TimeSpan.FromSeconds(15));
        fixture.Monitor.Current = Sample(fixture.Clock.Now, processName: "chrome");
        await fixture.Worker.TickAsync(CancellationToken.None);

        Assert.Empty(fixture.PolicyHandler.DiscoveryRequests);
        Assert.Single(fixture.UploadClient.Payloads);
    }

    private WorkerFixture CreateFixture(HostTrackingConfig config, params string[] policyJsonResponses)
    {
        var clock = new FakeClock(DateTimeOffset.Parse("2026-04-14T09:15:00Z"));
        var idleMonitor = new FakeIdleMonitor();
        var monitor = new FakeActiveWindowMonitor();
        var uploadClient = new FakeTrustedUploadClient();
        var configProvider = new FakeHostTrackingConfigProvider
        {
            Current = config
        };
        var policyHandler = new AllowlistMessageHandler(policyJsonResponses);
        var httpFactory = new StaticHttpClientFactory(new HttpClient(policyHandler));
        var options = Options.Create(new ObserverOptions
        {
            ApiBaseUrl = "http://127.0.0.1:5292",
            HeartbeatIntervalSeconds = 5,
            SleepGapThresholdMinutes = 5
        });
        var worker = new Worker(
            httpFactory,
            new UploadQueue(root, uploadClient, clock, NullLogger<UploadQueue>.Instance),
            configProvider,
            clock,
            idleMonitor,
            monitor,
            options,
            NullLogger<Worker>.Instance);

        return new WorkerFixture(worker, clock, idleMonitor, monitor, uploadClient, configProvider, policyHandler);
    }

    private static DesktopWindowSample Sample(DateTimeOffset capturedAt, string processName = "chrome")
    {
        return new DesktopWindowSample(
            ProcessName: processName,
            ProcessPath: $@"C:\Program Files\{processName}\{processName}.exe",
            CapturedAt: capturedAt);
    }

    private sealed record WorkerFixture(
        Worker Worker,
        FakeClock Clock,
        FakeIdleMonitor IdleMonitor,
        FakeActiveWindowMonitor Monitor,
        FakeTrustedUploadClient UploadClient,
        FakeHostTrackingConfigProvider ConfigProvider,
        AllowlistMessageHandler PolicyHandler);

    private sealed class StaticHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class AllowlistMessageHandler(params string[] policyJsonResponses) : HttpMessageHandler
    {
        public List<DiscoveryRequest> DiscoveryRequests { get; } = [];
        private int _policyRequestCount;
        public string? Profile = new string('A', 64);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
            {
                var body = request.Content?.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult() ?? string.Empty;
                DiscoveryRequests.Add(new DiscoveryRequest(request.RequestUri?.AbsolutePath ?? string.Empty, body));
            }

            var content = request.Method == HttpMethod.Get
                ? NextPolicyResponse()
                : "{}";

            if (request.Method == HttpMethod.Get && content.StartsWith('{'))
                content = content.Insert(1, "\"observerProfile\":" + System.Text.Json.JsonSerializer.Serialize(Profile) + ",");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            });
        }

        private string NextPolicyResponse()
        {
            if (policyJsonResponses.Length == 0)
            {
                return """{"apps":[{"processName":"chrome.exe","displayName":"Chrome","isAllowed":true,"isIgnored":false},{"processName":"msedge.exe","displayName":"Edge","isAllowed":true,"isIgnored":false}]}""";
            }

            var index = Math.Min(_policyRequestCount, policyJsonResponses.Length - 1);
            _policyRequestCount++;
            return policyJsonResponses[index];
        }
    }

    private sealed record DiscoveryRequest(string Path, string Body);
}
