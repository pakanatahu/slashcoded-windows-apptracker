using Microsoft.Extensions.Options;
using Microsoft.Win32;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
namespace Slashcoded.DesktopObserver;

public sealed class Worker : BackgroundService
{
    private static readonly TimeSpan AllowlistTtl = TimeSpan.FromMinutes(1);
    private readonly ILogger<Worker> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly UploadQueue _queue;
    private readonly IHostTrackingConfigProvider _hostTrackingConfigProvider;
    private readonly ISystemClock _clock;
    private readonly IIdleMonitor _idleMonitor;
    private readonly ObserverOptions _options;
    private readonly IActiveWindowMonitor _monitor;
    private readonly TimeSpan _heartbeatInterval;
    private readonly TimeSpan _sleepGapThreshold;
    private DesktopAppPolicy _policy = DesktopAppPolicy.Empty;
    private readonly HashSet<string> _reportedDiscoveries = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _allowlistExpires = DateTimeOffset.MinValue;
    private DesktopWindowSample? _activeSample;
    private DateTimeOffset? _activeStart;
    private string? _activeProfile;
    private DateTimeOffset _nextProfileWarning;
    private volatile bool _sleeping;
    private volatile bool _locked;
    private volatile bool _resetAfterResume;
    private DateTimeOffset _lastLoop = DateTimeOffset.MinValue;
    private DateTimeOffset _nextConfigRefresh = DateTimeOffset.MinValue;
    private bool _configInitialized;

    public Worker(
        IHttpClientFactory httpClientFactory,
        UploadQueue queue,
        IHostTrackingConfigProvider hostTrackingConfigProvider,
        ISystemClock clock,
        IIdleMonitor idleMonitor,
        IActiveWindowMonitor monitor,
        IOptions<ObserverOptions> options,
        ILogger<Worker> logger)
    {
        _httpClientFactory = httpClientFactory;
        _queue = queue;
        _hostTrackingConfigProvider = hostTrackingConfigProvider;
        _clock = clock;
        _idleMonitor = idleMonitor;
        _options = options.Value;
        _logger = logger;
        _heartbeatInterval = TimeSpan.FromSeconds(Math.Max(1, _options.HeartbeatIntervalSeconds));
        _sleepGapThreshold = TimeSpan.FromMinutes(Math.Max(1, _options.SleepGapThresholdMinutes));
        _monitor = monitor;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await TickAsync(stoppingToken);
                await Task.Delay(_heartbeatInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal service shutdown.
        }
        finally
        {
            _allowlistExpires = DateTimeOffset.MinValue;
            if (!_locked && !_sleeping && !_resetAfterResume)
                await FlushElapsedAsync(_clock.Now, CancellationToken.None, true, _hostTrackingConfigProvider.Current);
        }
    }

    internal async Task TickAsync(CancellationToken cancellationToken)
    {
        await ObserveAsync(cancellationToken);
        if (!_sleeping)
        {
            await EnsurePolicyAsync(cancellationToken);
            if (_policyFreshUntil > _clock.Now)
                await _queue.DrainAsync(_policy, cancellationToken);
        }
    }

    private async Task ObserveAsync(CancellationToken cancellationToken)
    {
        if (!_configInitialized)
        {
            await _hostTrackingConfigProvider.InitializeAsync(cancellationToken);
            _configInitialized = true;
            _nextConfigRefresh = _clock.Now.Add(_hostTrackingConfigProvider.RefreshInterval);
        }

        if (_sleeping || _locked)
        {
            _lastLoop = DateTimeOffset.MinValue;
            return;
        }

        if (_resetAfterResume)
        {
            ResetActiveTracking();
            _resetAfterResume = false;
            _lastLoop = DateTimeOffset.MinValue;
        }

        var sample = _monitor.TryCapture();
        var now = sample?.CapturedAt ?? _clock.Now;

        if (now >= _nextConfigRefresh)
        {
            await _hostTrackingConfigProvider.RefreshAsync(cancellationToken);
            _nextConfigRefresh = now.Add(_hostTrackingConfigProvider.RefreshInterval);
        }

        var config = _hostTrackingConfigProvider.Current;

        if (_lastLoop != DateTimeOffset.MinValue)
        {
            var gap = now - _lastLoop;
            if (gap > _sleepGapThreshold)
            {
                _logger.LogInformation("Detected long inactivity gap ({Gap}) - resetting observer state", gap);
                ResetActiveTracking();
                _lastLoop = now;
                return;
            }
        }

        // Never start a new interval using the previous heartbeat's profile.
        _allowlistExpires = DateTimeOffset.MinValue;
        await EnsurePolicyAsync(cancellationToken);
        var idleDuration = _idleMonitor.GetIdleDuration();
        if (idleDuration >= TimeSpan.FromSeconds(config.IdleThresholdSeconds))
        {
            var idleCutoff = now.Subtract(idleDuration).AddSeconds(config.IdleThresholdSeconds);
            if (_activeStart.HasValue && idleCutoff < _activeStart.Value)
            {
                idleCutoff = _activeStart.Value;
            }

            await FlushElapsedAsync(idleCutoff, cancellationToken, true, config);
            ResetActiveTracking();
            _lastLoop = now;
            return;
        }

        await EnsurePolicyAsync(cancellationToken);
        if (!_policy.MeasureEnabled)
        {
            ResetActiveTracking();
            _lastLoop = now;
            return;
        }

        if (sample is null)
        {
            await FlushElapsedAsync(now, cancellationToken, true, config);
            ResetActiveTracking();
            _lastLoop = now;
            return;
        }

        if (_activeSample is null)
        {
            await StartActiveSampleAsync(sample, now, cancellationToken);

            _lastLoop = now;
            return;
        }

        if (HasChanged(sample))
        {
            await FlushElapsedAsync(now, cancellationToken, true, config);
            await StartActiveSampleAsync(sample, now, cancellationToken);
        }
        else
        {
            await FlushElapsedAsync(now, cancellationToken, false, config);
        }

        _lastLoop = now;
    }

    private async Task StartActiveSampleAsync(DesktopWindowSample sample, DateTimeOffset start, CancellationToken cancellationToken)
    {
        _activeSample = sample;
        _activeProfile = CurrentProfile;
        await ReportDiscoveryIfNeededAsync(sample, cancellationToken);
        _activeStart = start;
    }

    private void ResetActiveTracking()
    {
        _activeSample = null;
        _activeProfile = null;
        _activeStart = null;
    }

    private bool HasChanged(DesktopWindowSample sample)
    {
        if (_activeSample is null)
        {
            return true;
        }

        return !string.Equals(sample.ProcessName, _activeSample.ProcessName, StringComparison.OrdinalIgnoreCase)
            || _activeProfile != CurrentProfile
            || sample.Window != _activeSample.Window
            || sample.ProcessId != _activeSample.ProcessId
            || sample.Binding?.SelectionId != _activeSample.Binding?.SelectionId
            || sample.Binding?.Repository != _activeSample.Binding?.Repository
            || !string.Equals(sample.ProcessPath, _activeSample.ProcessPath, StringComparison.OrdinalIgnoreCase);
    }

    private async Task FlushElapsedAsync(DateTimeOffset now, CancellationToken cancellationToken, bool flushAll, HostTrackingConfig config)
    {
        if (_activeSample is null || !_activeStart.HasValue)
        {
            return;
        }

        var start = _activeStart.Value;
        var elapsed = now - start;

        var segmentDuration = TimeSpan.FromSeconds(config.SegmentDurationSeconds);

        while (elapsed >= segmentDuration)
        {
            var segmentEnd = start.Add(segmentDuration);
            await PublishEventAsync(_activeSample, start, segmentEnd, config, cancellationToken);
            start = segmentEnd;
            elapsed = now - start;
        }

        if (flushAll && elapsed > TimeSpan.Zero)
        {
            await PublishEventAsync(_activeSample, start, now, config, cancellationToken);
            start = now;
        }

        _activeStart = start;
    }

    private async Task PublishEventAsync(DesktopWindowSample sample, DateTimeOffset segmentStart, DateTimeOffset segmentEnd, HostTrackingConfig config, CancellationToken cancellationToken)
    {
        var duration = segmentEnd - segmentStart;
        if (duration < TimeSpan.FromSeconds(1))
        {
            _logger.LogDebug("Skipping upload below minimum duration for {Process}", sample.ProcessName);
            return;
        }

        var normalizedProcessName = ObserverEventBuilder.NormalizeProcessName(sample.ProcessName, sample.ProcessPath);
        await EnsurePolicyAsync(cancellationToken);
        if (!_policy.IsRecordable(sample.ProcessName, sample.ProcessPath))
        {
            _logger.LogDebug("Skipping unapproved desktop app activity for {Process}", sample.ProcessName);
            return;
        }

        var payload = ObserverEventBuilder.Build(sample, segmentStart, segmentEnd, config);
        if (payload is null)
        {
            _logger.LogDebug("Skipping zero-length segment for {Process}", normalizedProcessName);
            return;
        }

        var owner = _activeProfile == CurrentProfile ? _activeProfile : null;
        if (owner is null)
        {
            if (_clock.Now >= _nextProfileWarning)
            {
                _logger.LogWarning("Skipped desktop activity without a consistent profile");
                _nextProfileWarning = _clock.Now.AddMinutes(1);
            }
            return;
        }
        if (!_queue.Enqueue(payload with { ObserverProfile = owner }))
        {
            _logger.LogError("Dropped new observer segment because the queue is full or unavailable");
        }
    }

    private async Task ReportDiscoveryIfNeededAsync(DesktopWindowSample sample, CancellationToken cancellationToken)
    {
        await EnsurePolicyAsync(cancellationToken);
        if (!_policy.MeasureEnabled || !_policy.DiscoveryEnabled)
        {
            return;
        }

        if (_policy.IsKnown(sample.ProcessName, sample.ProcessPath))
        {
            return;
        }

        await ReportDiscoveryAsync(sample, cancellationToken);
    }

    private DateTimeOffset _policyFreshUntil;
    private string? CurrentProfile => _policyFreshUntil > _clock.Now ? _policy.ObserverProfile : null;

    private async Task EnsurePolicyAsync(CancellationToken cancellationToken)
    {
        if (_clock.Now < _allowlistExpires)
        {
            return;
        }

        try
        {
            var client = _httpClientFactory.CreateClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(1));
            using var response = await client.GetAsync($"{_options.ApiBaseUrl}/api/desktop/apps/policy", timeout.Token);
            response.EnsureSuccessStatusCode();
            var dto = await response.Content.ReadFromJsonAsync<DesktopPolicyResponse>(cancellationToken: cancellationToken)
                ?? DesktopPolicyResponse.Empty;
            _policy = DesktopAppPolicy.FromResponse(
                dto.MeasureEnabled,
                dto.DiscoveryEnabled,
                dto.AllowedApps,
                dto.IgnoredApps,
                dto.Apps,
                dto.ObserverProfile);
            _allowlistExpires = _clock.Now.Add(AllowlistTtl);
            _policyFreshUntil = _allowlistExpires;
        }
        catch (Exception ex)
        {
            _policyFreshUntil = DateTimeOffset.MinValue;
            _logger.LogWarning(ex, "Failed to refresh desktop app policy");
            _allowlistExpires = _clock.Now.AddSeconds(10);
        }
    }

    private async Task ReportDiscoveryAsync(DesktopWindowSample sample, CancellationToken cancellationToken)
    {
        var normalizedProcessName = ObserverEventBuilder.NormalizeProcessName(sample.ProcessName, sample.ProcessPath);
        if (!_reportedDiscoveries.Add(normalizedProcessName))
        {
            return;
        }

        try
        {
            var displayName = ResolveDisplayName(sample);
            var payload = new
            {
                processName = normalizedProcessName,
                displayName
            };
            var client = _httpClientFactory.CreateClient();
            var response = await client.PostAsJsonAsync($"{_options.ApiBaseUrl}/api/desktop/apps/discover", payload, cancellationToken);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to report desktop app discovery for {App}", normalizedProcessName);
            _reportedDiscoveries.Remove(normalizedProcessName);
        }
    }

    private static string ResolveDisplayName(DesktopWindowSample sample) =>
        ObserverEventBuilder.Build(sample, sample.CapturedAt, sample.CapturedAt.AddSeconds(1), HostTrackingConfig.Default)
            ?.Events[0]
            .DisplayName ?? sample.ProcessName;

    internal void SetLocked(bool locked)
    {
        _resetAfterResume = true;
        _locked = locked;
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock) SetLocked(true);
        if (e.Reason == SessionSwitchReason.SessionUnlock) SetLocked(false);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            _sleeping = true;
            _logger.LogInformation("System suspend detected, pausing Desktop Observer");
        }
        else if (e.Mode == PowerModes.Resume)
        {
            _sleeping = false;
            _resetAfterResume = true;
            _logger.LogInformation("System resume detected, resetting Desktop Observer state");
        }
    }

    public override void Dispose()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        base.Dispose();
    }

    private sealed record DesktopPolicyResponse(
        string? ConfigVersion,
        bool? MeasureEnabled,
        bool? DiscoveryEnabled,
        IReadOnlyList<DesktopAppPolicyEntry>? AllowedApps,
        IReadOnlyList<DesktopAppPolicyEntry>? IgnoredApps,
        IReadOnlyList<DesktopAppPolicyEntry>? Apps,
        string? ObserverProfile = null)
    {
        public static DesktopPolicyResponse Empty { get; } = new(
            null,
            null,
            null,
            Array.Empty<DesktopAppPolicyEntry>(),
            Array.Empty<DesktopAppPolicyEntry>(),
            Array.Empty<DesktopAppPolicyEntry>());
    }
}
