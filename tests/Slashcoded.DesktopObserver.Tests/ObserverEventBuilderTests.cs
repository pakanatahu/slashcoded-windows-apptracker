namespace Slashcoded.DesktopObserver.Tests;

using Slashcoded.DesktopObserver;
using System.Text.Json;
using Xunit;

public sealed class ObserverEventBuilderTests
{
    [Fact]
    public void MappedWirePayloadOnlyIncludesCanonicalKeyAndFocus()
    {
        var sample = Sample with { Window = 10, ProcessId = 42,
            Selection = new SelectedSession(10, 42, 123, Sample.CapturedAt, "example.org/team/a") };
        var request = ObserverEventBuilder.Build(sample, Sample.CapturedAt, Sample.CapturedAt.AddSeconds(2),
            HostTrackingConfig.Default)!;
        var element = JsonSerializer.SerializeToElement(request, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var payload = element.GetProperty("events")[0].GetProperty("payload");
        Assert.Equal(2, payload.EnumerateObject().Count());
        Assert.Equal("example.org/team/a", payload.GetProperty("vcs_repo").GetString());
        Assert.Equal("mapped", payload.GetProperty("focus").GetString());
    }

    [Theory]
    [InlineData(11, 42, 0, "example.org/team/repo")]
    [InlineData(10, 43, 0, "example.org/team/repo")]
    [InlineData(10, 42, -1, "example.org/team/repo")]
    [InlineData(10, 42, 0, "https://secret@example.org/team/repo")]
    [InlineData(10, 42, 0, "example.org/../repo")]
    public void InvalidBindingNeverLeavesDevice(int hwnd, uint pid, int offset, string key)
    {
        var sample = Sample with { Window = 10, ProcessId = 42,
            Selection = new SelectedSession(hwnd, pid, 123, Sample.CapturedAt.AddSeconds(offset), key) };
        var request = ObserverEventBuilder.Build(sample, Sample.CapturedAt, Sample.CapturedAt.AddSeconds(2),
            HostTrackingConfig.Default)!;
        Assert.Null(request.Events.Single().Payload!.Repository);
        var json = JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain(key, json);
        Assert.DoesNotContain("processId", json);
        Assert.DoesNotContain("selection", json);
        Assert.Contains("unmapped", json);
    }

    private static readonly DesktopWindowSample Sample = new(
        ProcessName: "chrome",
        ProcessPath: @"C:\Program Files\Google\Chrome\Application\chrome.exe",
        CapturedAt: DateTimeOffset.Parse("2026-04-14T09:15:15Z"));

    [Fact]
    public void Build_AppEvent_IncludesSharedTimingMetadata()
    {
        var config = new HostTrackingConfig(15, 300, "2026-04-14T00:00:00.0000000Z", DateTimeOffset.Parse("2026-04-14T00:00:00Z"));

        var request = ObserverEventBuilder.Build(
            Sample,
            DateTimeOffset.Parse("2026-04-14T09:15:15Z"),
            DateTimeOffset.Parse("2026-04-14T09:15:30Z"),
            config);

        Assert.NotNull(request);
        var evt = request.Events[0];
        Assert.Equal("v3", request.ContractVersion);
        Assert.Equal("app", evt.Kind);
        Assert.Equal("desktop", evt.Producer);
        Assert.Equal("2026-04-14T00:00:00.0000000Z", evt.TrackerConfigVersion);
        Assert.Equal(15, evt.SegmentDurationSeconds);
        Assert.Equal(300, evt.IdleThresholdSeconds);
    }

    [Fact]
    public void Build_AppEvent_UsesSegmentEndAsOccurredAt()
    {
        var segmentEnd = DateTimeOffset.Parse("2026-04-14T09:15:30Z");

        var request = ObserverEventBuilder.Build(
            Sample,
            DateTimeOffset.Parse("2026-04-14T09:15:15Z"),
            segmentEnd,
            HostTrackingConfig.Default);

        Assert.NotNull(request);
        Assert.Equal(segmentEnd.ToUniversalTime().ToString("O"), request.Events[0].OccurredAt);
    }

    [Fact]
    public void Build_AppEvent_DurationMatchesSegmentTimestamps()
    {
        var request = ObserverEventBuilder.Build(
            Sample,
            DateTimeOffset.Parse("2026-04-14T09:15:15Z"),
            DateTimeOffset.Parse("2026-04-14T09:15:30Z"),
            HostTrackingConfig.Default);

        Assert.NotNull(request);
        Assert.Equal(15_000, request.Events[0].DurationMs);
    }

    [Fact]
    public void Build_AppEvent_IncludesProducerTimezoneMetadata()
    {
        var request = ObserverEventBuilder.Build(
            Sample,
            DateTimeOffset.Parse("2026-04-14T09:15:15Z"),
            DateTimeOffset.Parse("2026-04-14T09:15:30Z"),
            HostTrackingConfig.Default);

        Assert.NotNull(request);
        var evt = request.Events[0];
        Assert.Equal("producer", evt.TimezoneSource);
        Assert.NotNull(evt.WindowsTimezone);
        Assert.InRange(evt.TimezoneOffsetMinutes.GetValueOrDefault(), -720, 840);
    }

    [Fact]
    public void Build_AppEvent_DoesNotSerializeWindowTitle()
    {
        var request = ObserverEventBuilder.Build(
            Sample,
            DateTimeOffset.Parse("2026-04-14T09:15:15Z"),
            DateTimeOffset.Parse("2026-04-14T09:15:30Z"),
            HostTrackingConfig.Default);

        Assert.NotNull(request);
        var json = JsonSerializer.Serialize(request);
        Assert.DoesNotContain("windowTitle", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_AppEvent_ClampsDurationToConfiguredSegmentDuration()
    {
        var config = new HostTrackingConfig(10, 300, "v1", DateTimeOffset.Parse("2026-04-14T00:00:00Z"));

        var request = ObserverEventBuilder.Build(
            Sample,
            DateTimeOffset.Parse("2026-04-14T09:15:15Z"),
            DateTimeOffset.Parse("2026-04-14T09:15:45Z"),
            config);

        Assert.NotNull(request);
        Assert.Equal(10_000, request.Events[0].DurationMs);
    }

    [Fact]
    public void Build_AppEvent_ReusesEventId_ForSameClosedSegment()
    {
        var start = DateTimeOffset.Parse("2026-04-14T09:15:15Z");
        var end = DateTimeOffset.Parse("2026-04-14T09:15:30Z");

        var first = ObserverEventBuilder.Build(Sample, start, end, HostTrackingConfig.Default);
        var second = ObserverEventBuilder.Build(Sample, start, end, HostTrackingConfig.Default);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(first.Events[0], second.Events[0]);
    }

    [Fact]
    public void Build_AppEvent_ReturnsNull_ForNonPositiveDuration()
    {
        var timestamp = DateTimeOffset.Parse("2026-04-14T09:15:15Z");

        var request = ObserverEventBuilder.Build(Sample, timestamp, timestamp, HostTrackingConfig.Default);

        Assert.Null(request);
    }
}
