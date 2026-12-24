# Slashcoded.DesktopObserver

Windows desktop activity observer used by Slashcoded Desktop. It measures foreground app focus on Windows and uploads neutral host-surface `app` events to the local Slashcoded API `v3` ingestion contract.

## What it does

- Polls the active window/process at a regular interval.
- Resolves the app/process into a stable name.
- Fetches shared host timing from the local API before foreground observing starts.
- Segments the current foreground app using the host `segmentDurationSeconds` value.
- Stops emitting focused app slices when idle time reaches the host `idleThresholdSeconds` value.
- Emits neutral `contractVersion = "v3"` desktop `app` events and sends them to the local API for normalization into `activity_events_v2`.
- Polls the local API desktop policy to control measurement, uploads, and unknown-app discovery.
- Registers a trusted source once and signs each upload with trust headers.

## Configuration

Set these under `Observer` in `appsettings.json`:

- `ApiBaseUrl` must point directly to the local API on a numeric loopback address, such as `http://127.0.0.1:5292`.
- `HeartbeatIntervalSeconds`: Polling interval for foreground window checks.
- `SleepGapThresholdMinutes`: Gap duration that triggers a reset of observer state.

The app still falls back to the legacy `Tracker` section if `Observer` is missing.

Segment duration and idle cutoff are not local observer settings. The observer discovers them from:

- `GET {ApiBaseUrl}/api/host/handshake`
- `GET {ApiBaseUrl}/api/host/tracking-config`

Startup order:

1. Discover the local API with `/api/host/handshake`.
2. Fetch `/api/host/tracking-config`.
3. Cache the config in memory.
4. Start foreground app observing with that config.
5. Refresh the config every 5 minutes.

If startup or refresh fails, the observer keeps the last known good config. Before the first successful fetch, it uses the shared defaults: `segmentDurationSeconds = 15` and `idleThresholdSeconds = 300`.

## How Slashcoded uses it

Slashcoded Desktop runs this observer as a background process. The local API receives events and writes them into the local database. The analytics pipeline then includes desktop activity in heatmaps, summaries, and reports.

## How to integrate it in your own app

1. Run the observer as a background process or service on Windows.
2. Provide a local HTTP endpoint that accepts activity events.
3. Map incoming events into your own storage or analytics pipeline.

## Integration guide

The observer posts JSON to the local API at `POST {ApiBaseUrl}/api/upload`.

### Shared timing contract

The local API must expose `GET {ApiBaseUrl}/api/host/tracking-config` and return JSON like:

```json
{
  "segmentDurationSeconds": 15,
  "idleThresholdSeconds": 300,
  "configVersion": "2026-04-14T00:00:00.0000000Z",
  "updatedAt": "2026-04-14T00:00:00.0000000Z"
}
```

Foreground app event rules:

- A segment never exceeds `segmentDurationSeconds`.
- `durationMs` is the emitted segment duration.
- `occurredAt` is the segment end time in UTC.
- Process identity changes close the current segment and start a new one.
- Idle cutoff closes the current segment and suppresses further focused slices until activity returns.
- User return after idle starts a new segment instead of extending the pre-idle segment.

### Foreground attribution

Observed focus is an estimate based on one foreground window across all monitors. It does not prove that someone typed or worked. Changing the window, process or selected session ends the slice. Losing the foreground stops accrual. Locking discards the open partial slice. Activity resumes from a fresh sample after unlock.

The standard build sends `payload.focus = "unmapped"`. A host can provide an in-process `ISelectedSessionSource` only if it can verify a single current selection for that exact window, process and sample time. Return null for missing or ambiguous selections. Use a stable positive selection ID that changes when the user switches sessions. Never infer a selection from a process name or a recent background event.

A matching selection sends `payload.focus = "mapped"` and `payload.vcs_repo` with a canonical lower-case remote key such as `example.org/team/project`. Only plain dotted hosts and safe path components are supported. Window handles, process IDs and selection IDs stay in memory. The observer never reads titles or prompts.

### Trusted source enrollment

Existing credentials continue to sign uploads. When a credential is missing or rejected, uploads pause. Pending activity stays encrypted on this computer under the queue limits below. Pairing never changes your tracking preference.

1. When Windows App Observer shows a code, open **Review observer pairing requests** in the Slashcoded tray menu.
2. Check that the request identifies **desktop-observer / desktop** and that all 16 characters match. If anything differs, deny the request and cancel the prompt.
3. Choose **Pair** in the tray, then **OK** in the observer prompt within two minutes. If you cancel or the code expires, the observer can ask again after five minutes when an eligible upload is pending.

The observer sends the same fields to `POST /api/security/sources/pairing` and `POST /api/security/sources/register`. The claim uses a one-use proof held in memory. An unapproved claim never authorizes an upload.

Request body:

```json
{
  "clientId": "desktop-observer",
  "clientType": "desktop",
  "machineId": "<stable-machine-id>",
  "displayName": "Windows App Observer"
}
```

The observer persists the returned `sourceId` and `secret` in user-local app data using Windows DPAPI.

### Trusted upload headers

Each upload request includes:

- `X-Sc-Source-Id`
- `X-Sc-Timestamp` (unix-ms)
- `X-Sc-Nonce` (new per request)
- `X-Sc-Signature` (HMAC-SHA256 base64)

Signature base string:

```text
METHOD + "\n" + PATH + "\n" + TIMESTAMP + "\n" + NONCE + "\n" + SHA256_BASE64(rawBodyBytes)
```

The observer signs exact outbound body bytes and regenerates timestamp/nonce/signature on retry.

### Desktop policy and discovery contract

The observer expects the local API to expose `GET {ApiBaseUrl}/api/desktop/apps/policy` and return JSON like:

```json
{
  "configVersion": "2026-05-13T17:00:00.0000000Z",
  "measureEnabled": true,
  "discoveryEnabled": true,
  "allowedApps": [
    {
      "processName": "explorer.exe",
      "displayName": "Windows Explorer"
    }
  ],
  "ignoredApps": [
    {
      "processName": "steam.exe",
      "displayName": "Steam"
    }
  ]
}
```

The desktop policy controls measurement, discovery, and upload suppression:

- `measureEnabled = false` stops foreground measurement and uploads. If it changes to `false` while a segment is active, the observer discards that segment without upload.
- `discoveryEnabled = false` stops unknown-app discovery.
- `allowedApps` are eligible for measurement and upload when measurement is enabled.
- `ignoredApps` are not measured, uploaded, or discovered.
- Apps absent from both lists are unknown. When measurement and discovery are enabled, the observer immediately reports the unknown app on first foreground observation without waiting for the next upload slice.

For legacy local APIs, the observer still accepts an `apps` list with `isAllowed` and `isIgnored` flags. Legacy rows with `isAllowed = true` and `isIgnored = false` are treated as allowed apps. Legacy rows with `isIgnored = true` are treated as ignored apps. Missing `measureEnabled` and `discoveryEnabled` values default to `true`.

Unknown apps can still be reported to:

`POST {ApiBaseUrl}/api/desktop/apps/discover`

### Data contract

The request body is an object with `contractVersion = "v3"` and an `events` array. Each event uses the following shape:

```json
{
  "contractVersion": "v3",
  "events": [
    {
      "kind": "app",
      "producer": "desktop",
      "occurredAt": "2026-03-14T08:31:30.0000000Z",
      "durationMs": 15000,
      "processName": "explorer.exe",
      "displayName": "Windows Explorer",
      "timezone": "Europe/Copenhagen",
      "timezoneOffsetMinutes": 60,
      "timezoneSource": "producer",
      "windowsTimezone": "Romance Standard Time",
      "trackerConfigVersion": "2026-04-14T00:00:00.0000000Z",
      "segmentDurationSeconds": 15,
      "idleThresholdSeconds": 300
    }
  ]
}
```

Notes:

- `occurredAt` is UTC ISO 8601 and must match the segment end time.
- `kind` is always neutral `"app"` and `producer` is always `"desktop"`.
- `processName` is the normalized executable name, such as `chrome.exe`.
- `displayName` is recommended metadata when available.
- `producer`, `timezoneSource`, and `trackerConfigVersion` are preserved ingestion-contract field names for compatibility.
- `trackerConfigVersion`, `segmentDurationSeconds`, and `idleThresholdSeconds` are diagnostic metadata showing the timing config used to emit the slice.
- Upload payloads above `16KB` are rejected client-side.

The observer is designed to be source-agnostic. If your app exposes an HTTP API that accepts JSON activity events, you can reuse the observer to capture Windows app usage and feed your system.

## Offline delivery

Install a compatible receiver first. Its desktop policy must supply a stable, opaque `observerProfile` (64 uppercase hexadecimal characters) scoped to the local database and user. The observer refreshes the policy on each active heartbeat. It skips new intervals with missing or changing identity, including when policy is offline. Previously saved entries remain pending during outages. Older unowned records stay on disk and cannot be rebound automatically.

The observer includes the original profile in the signed request and rechecks policy before each attempt, including after credential rotation. The receiver must reject a different profile before accepting `POST /api/upload`. A profile identifier is a routing constraint, never an authorization credential. Profiles share one capacity limit for each API destination.

The worker saves each approved segment before signing and sending it. Windows protects pending data for the current user under `%LOCALAPPDATA%\Slashcoded\DesktopObserver\queue`, separately for each configured API base URL. Each entry holds one activity request, without credentials or signatures. A retry signs the same event again. Receivers must deduplicate identical events for the same user because a successful response can be lost.

On startup and each awake heartbeat the worker needs a successful policy refresh within the last minute to replay. It checks up to 32 entries in age order, sends up to 16 and cancels delivery after one second. Failures pause delivery for 5 seconds, doubling to 5 minutes. Restart resets the delay. A persistent upload error can hold up later entries. Disabled or unapproved apps and unreadable entries stay on disk and are skipped. The observer deletes entries only after HTTP success.

Each destination retains up to 4,096 entries of at most 16 KiB each, plus one temporary write. There is no automatic expiration. If full, oversized or unable to save, the worker logs an error and drops the incoming segment. Stop the observer before clearing pending data. Clearing it loses unsent activity.

## Notes

- It is Windows-only.
- Data stays on the local machine unless your API forwards it elsewhere.
- This service is not standalone; without a local API that accepts uploads, it will not record useful activity. Discovery deduplication also expects the allowlist endpoint.
- See `CHANGELOG.md` and `docs/releases/` for release notes.
