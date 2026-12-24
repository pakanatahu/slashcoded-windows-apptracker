using Microsoft.Extensions.Logging.Abstractions;
using Slashcoded.DesktopObserver.Tests.Fakes;
using Xunit;

namespace Slashcoded.DesktopObserver.Tests;

public sealed class UploadQueueTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private readonly FakeClock clock = new(DateTimeOffset.UnixEpoch);
    private readonly Sender sender = new();
    private static readonly string Owner = new('A', 64);
    private readonly DesktopAppPolicy policy = DesktopAppPolicy.FromResponse(true, false,
        [new("tool", null, true, false)], null, null, Owner);

    private UploadQueue Open() => new(root, sender, clock, NullLogger<UploadQueue>.Instance, capacity: 2);
    private ObserverUploadRequest Event(int seconds) => ObserverEventBuilder.Build(
        new("tool", null, clock.Now), clock.Now, clock.Now.AddSeconds(seconds), HostTrackingConfig.Default)!
        with { ObserverProfile = Owner };

    [Fact]
    public async Task LegacyUnownedAndForeignEntriesShareCapacityAndNeverRebind()
    {
        var queue = Open();
        Assert.True(queue.Enqueue(Event(1) with { ObserverProfile = null }));
        Assert.True(queue.Enqueue(Event(1) with { ObserverProfile = new string('B', 64) }));
        Assert.False(queue.Enqueue(Event(1)));
        await Open().DrainAsync(policy, default);
        Assert.Empty(sender.Attempts);
        Assert.Equal(2, Directory.GetFiles(root, "*.pending").Length);
    }

    [Fact]
    public async Task LostAck_ReplaysIdenticalSegmentOnceAfterRestart()
    {
        var queue = Open();
        Assert.True(queue.Enqueue(Event(1)));
        Assert.True(queue.Enqueue(Event(1)));
        sender.Fail = true;
        await queue.DrainAsync(policy, default);
        await queue.DrainAsync(policy, default);
        Assert.Single(sender.Attempts);
        Assert.DoesNotContain("tool.exe", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(
            Assert.Single(Directory.GetFiles(root, "*.pending")))));
        sender.Fail = false;
        await Open().DrainAsync(DesktopAppPolicy.Empty, default);
        Assert.Single(sender.Attempts);
        await Open().DrainAsync(policy, default);
        await Open().DrainAsync(policy, default);
        Assert.Equal(2, sender.Attempts.Count);
        Assert.Single(sender.Attempts.Distinct());
        Assert.Empty(Directory.GetFiles(root, "*.pending"));
    }

    [Fact]
    public async Task FullQueueKeepsOldestAndRetriesAfterBackoff()
    {
        var queue = Open();
        Assert.True(queue.Enqueue(Event(1)));
        Assert.True(queue.Enqueue(Event(2)));
        Assert.False(queue.Enqueue(Event(3)));
        sender.Fail = true;
        await queue.DrainAsync(policy, default);
        clock.Advance(TimeSpan.FromSeconds(4));
        await queue.DrainAsync(policy, default);
        Assert.Single(sender.Attempts);
        clock.Advance(TimeSpan.FromSeconds(1));
        sender.Fail = false;
        await queue.DrainAsync(policy, default);
        Assert.Equal(3, sender.Attempts.Count);
        Assert.Equal(2, sender.Attempts.Distinct().Count());
        Assert.Empty(Directory.GetFiles(root, "*.pending"));
    }

    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public async Task ReapprovedEntryIsRevisitedEvenWithNewArrivals()
    {
        var queue = Open();
        Assert.True(queue.Enqueue(Event(1)));
        await queue.DrainAsync(DesktopAppPolicy.Empty, default);
        Assert.True(queue.Enqueue(Event(2)));
        await queue.DrainAsync(policy, default);
        Assert.Equal(2, sender.Attempts.Count);
    }

    [Fact]
    public async Task StalledDeliveryCancelsWithoutDeletingPendingSegment()
    {
        var queue = Open();
        Assert.True(queue.Enqueue(Event(1)));
        sender.Stall = true;
        await queue.DrainAsync(policy, default).WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Single(sender.Attempts);
        Assert.Single(Directory.GetFiles(root, "*.pending"));
    }

    private sealed class Sender : ITrustedUploadClient
    {
        public bool Fail;
        public bool Stall;
        public List<string> Attempts { get; } = [];
        public Task PostSignedJsonAsync(HttpMethod method, string path, object payload, CancellationToken token)
        {
            Attempts.Add(System.Text.Json.JsonSerializer.Serialize(payload));
            if (Stall) return Task.Delay(Timeout.Infinite, token);
            if (Fail) throw new HttpRequestException();
            return Task.CompletedTask;
        }
    }
}
