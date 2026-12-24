using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Slashcoded.DesktopObserver;

// Single writer and reader, both driven by the worker heartbeat.
public sealed class UploadQueue
{
    private const int MaxBytes = 16 * 1024;
    private readonly string root;
    private readonly ITrustedUploadClient sender;
    private readonly ISystemClock clock;
    private readonly ILogger<UploadQueue> logger;
    private readonly int capacity;
    private DateTimeOffset retryAt;
    private int delaySeconds = 5;
    private int scanOffset;

    public UploadQueue(IOptions<ObserverOptions> options, ITrustedUploadClient sender,
        ISystemClock clock, ILogger<UploadQueue> logger)
        : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Slashcoded", "DesktopObserver", "queue", Key(Encoding.UTF8.GetBytes(options.Value.ApiBaseUrl))),
            sender, clock, logger) { }

    internal UploadQueue(string root, ITrustedUploadClient sender, ISystemClock clock,
        ILogger<UploadQueue> logger, int capacity = 4096)
    {
        this.root = root;
        this.sender = sender;
        this.clock = clock;
        this.logger = logger;
        this.capacity = capacity;
    }

    private static string Key(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public bool Enqueue(ObserverUploadRequest request)
    {
        try
        {
            Directory.CreateDirectory(root);
            using var writer = new FileStream(Path.Combine(root, "queue.lock"), FileMode.OpenOrCreate,
                FileAccess.Write, FileShare.None);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(request);
            var file = Path.Combine(root, Key(bytes) + ".pending");
            if (File.Exists(file)) return true;
            if (bytes.Length > MaxBytes || Directory.EnumerateFiles(root, "*.pending").Take(capacity).Count() >= capacity)
                return false;

            var encrypted = ProtectedData.Protect(bytes, Encoding.UTF8.GetBytes(root), DataProtectionScope.CurrentUser);
            if (encrypted.Length > MaxBytes) return false;
            var temp = Path.Combine(root, "writing.tmp");
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(encrypted);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return false;
        }
    }

    public async Task DrainAsync(DesktopAppPolicy policy, CancellationToken token)
    {
        if (!policy.MeasureEnabled || clock.Now < retryAt || !Directory.Exists(root)) return;
        try
        {
            var sent = 0;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(1));
            var files = new DirectoryInfo(root).GetFiles("*.pending")
                .OrderBy(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, StringComparer.Ordinal).ToArray();
            if (scanOffset >= files.Length) scanOffset = 0;
            foreach (var file in files.Skip(scanOffset).Take(32))
            {
                budget.Token.ThrowIfCancellationRequested();
                ObserverUploadRequest request;
                try
                {
                    if (file.Length > MaxBytes) throw new InvalidDataException();
                    var bytes = ProtectedData.Unprotect(File.ReadAllBytes(file.FullName),
                        Encoding.UTF8.GetBytes(root), DataProtectionScope.CurrentUser);
                    if (Key(bytes) != Path.GetFileNameWithoutExtension(file.Name)) throw new InvalidDataException();
                    request = JsonSerializer.Deserialize<ObserverUploadRequest>(bytes) ?? throw new InvalidDataException();
                    if (request.Events is not [{ ProcessName: not null }]) throw new InvalidDataException();
                }
                catch (Exception ex) when (ex is CryptographicException or JsonException or InvalidDataException or IOException)
                {
                    logger.LogWarning("Retaining unreadable observer queue entry");
                    scanOffset++;
                    continue;
                }

                if (!DesktopAppPolicy.ValidProfile(request.ObserverProfile)
                    || request.ObserverProfile != policy.ObserverProfile
                    || !policy.IsRecordable(request.Events[0].ProcessName, null))
                {
                    scanOffset++;
                    continue;
                }
                await sender.PostSignedJsonAsync(HttpMethod.Post, "/api/upload", request, budget.Token);
                file.Delete();
                delaySeconds = 5;
                if (++sent == 16) break;
            }
            if (scanOffset + sent >= files.Length) scanOffset = 0;
        }
        catch (PairingPendingException)
        {
            retryAt = clock.Now.AddSeconds(5);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            retryAt = clock.Now.AddSeconds(delaySeconds);
            logger.LogWarning("Observer queue paused for {DelaySeconds} seconds", delaySeconds);
            delaySeconds = Math.Min(300, delaySeconds * 2);
        }
    }
}
