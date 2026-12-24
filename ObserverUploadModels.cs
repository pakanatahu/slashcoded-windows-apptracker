namespace Slashcoded.DesktopObserver;

public sealed record ObserverUploadRequest(
    string ContractVersion,
    IReadOnlyList<ObserverUploadEvent> Events,
    string? ObserverProfile = null);

public sealed record ObserverUploadEvent(
    string Kind,
    string Producer,
    string OccurredAt,
    long DurationMs,
    string ProcessName,
    string DisplayName,
    string? TrackerConfigVersion,
    int SegmentDurationSeconds,
    int IdleThresholdSeconds,
    string? Timezone = null,
    int? TimezoneOffsetMinutes = null,
    string? TimezoneSource = null,
    string? WindowsTimezone = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    FocusPayload? Payload = null);

public sealed record FocusPayload(string Focus,
    [property: System.Text.Json.Serialization.JsonPropertyName("vcs_repo")]
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Repository);
