using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using BackThread.Transport;

namespace BackThread.Host.Mesh;

/// <summary>
/// Manages two-way Shared Clipboard synchronization (UTF-8 text &lt;= 256 KB + PNG &lt;= 10 MB via Bulk TLS)
/// with 15-second <c>(originDeviceId, sha256)</c> anti-echo deduplication and a bounded 20-item history.
/// </summary>
public sealed class ClipboardSyncCoordinator : IDisposable
{
    public const int AntiEchoWindowMs = 15_000;

    private readonly string cacheDirectory;
    private readonly string settingsPath;
    private readonly string localNodeId;
    private readonly string localName;
    private readonly Lock gate = new();

    private readonly Dictionary<string, long> recentSeenHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> recentAppliedSha = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ClipboardHistoryEntry> history = new(24);

    private ClipboardSyncSettings settings;
    private long seqCounter;
    private string? lastOriginDeviceId;
    private long lastSyncTimestampMs;
    private bool disposed;

    public Func<ClipboardSyncWireMessage, CancellationToken, Task>? BroadcastMessageAsync { get; set; }
    public Func<string, string, long, string?, int, string?, CancellationToken, Task<byte[]?>>? PullRemoteImageAsync { get; set; }
    public Func<string, string, (string BulkHost, int BulkPort, string Fingerprint)?>? RegisterBulkImageOffer { get; set; }
    public Func<string, bool>? ApplyLocalText { get; set; }
    public Func<byte[], bool>? ApplyLocalPng { get; set; }
    public event Action<string>? Log;
    public event Action<ClipboardHistoryEntry>? HistoryChanged;

    public ClipboardSyncCoordinator(string dataDirectory, string localNodeId, string localName)
    {
        Directory.CreateDirectory(dataDirectory);
        this.settingsPath = Path.Combine(dataDirectory, "clipboard-sync.json");
        this.cacheDirectory = Path.Combine(dataDirectory, "clipboard-cache");
        Directory.CreateDirectory(this.cacheDirectory);
        this.localNodeId = localNodeId;
        this.localName = localName;
        this.settings = LoadSettings(this.settingsPath);
        PruneOrphanCacheFiles();
    }

    public ClipboardSyncStatusSnapshot GetStatusSnapshot(bool includeFullText = true)
    {
        lock (gate)
        {
            var items = includeFullText
                ? history.ToArray()
                : history.Select(h => h with { Text = null }).ToArray();
            return new ClipboardSyncStatusSnapshot(
                Enabled: settings.Enabled,
                SyncImages: settings.SyncImages,
                HistoryCount: history.Count,
                History: items,
                LastOriginDeviceId: lastOriginDeviceId,
                LastSyncTimestampMs: lastSyncTimestampMs);
        }
    }

    public ClipboardSyncStatusSnapshot UpdateSettings(ClipboardSetRequest req)
    {
        lock (gate)
        {
            settings = settings with
            {
                Enabled = req.Enabled ?? settings.Enabled,
                SyncImages = req.SyncImages ?? settings.SyncImages
            };
            SaveSettings();
        }
        return GetStatusSnapshot();
    }

    public async Task<bool> OnLocalClipboardChangedAsync(string? text, byte[]? pngBytes, CancellationToken ct = default)
    {
        ClipboardSyncSettings cfg;
        lock (gate) cfg = settings;
        if (!cfg.Enabled)
            return false;

        long now = Environment.TickCount64;
        long utcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (!string.IsNullOrEmpty(text))
        {
            if (Encoding.UTF8.GetByteCount(text) > WindowsClipboardWatcher.MaxTextBytes)
                return false;
            string sha = ComputeSha256Hex(Encoding.UTF8.GetBytes(text));
            lock (gate)
            {
                PruneExpiredLocked(now);
                if (recentAppliedSha.TryGetValue(sha, out long exp) && exp > now)
                    return false; // Prevent re-broadcasting remote text just applied locally
                string key = MakeDedupeKey(localNodeId, sha);
                if (recentSeenHashes.TryGetValue(key, out long seenExp) && seenExp > now)
                    return false;
                recentSeenHashes[key] = now + AntiEchoWindowMs;
                recentAppliedSha[sha] = now + AntiEchoWindowMs;
                lastOriginDeviceId = localNodeId;
                lastSyncTimestampMs = utcMs;
            }

            long seq = Interlocked.Increment(ref seqCounter);
            string preview = text.ReplaceLineEndings(" ").Trim();
            if (preview.Length > 140) preview = preview[..140] + "…";
            var entry = new ClipboardHistoryEntry(
                Id: "clip-" + seq,
                OriginDeviceId: localNodeId,
                OriginName: localName,
                Mime: "text/plain",
                Sha256: sha,
                Preview: preview,
                Text: text,
                ImageFilePath: null,
                SizeBytes: Encoding.UTF8.GetByteCount(text),
                TimestampMs: utcMs);
            AddHistoryLocked(entry);

            var wire = new ClipboardSyncWireMessage(
                OriginDeviceId: localNodeId,
                OriginName: localName,
                Seq: seq,
                Mime: "text/plain",
                Sha256: sha,
                Text: text,
                TimestampMs: utcMs);
            if (BroadcastMessageAsync is not null)
                await BroadcastMessageAsync(wire, ct).ConfigureAwait(false);
            return true;
        }

        if (pngBytes is { Length: > 0 } && cfg.SyncImages && pngBytes.Length <= WindowsClipboardWatcher.MaxImageBytes)
        {
            string sha = ComputeSha256Hex(pngBytes);
            lock (gate)
            {
                PruneExpiredLocked(now);
                if (recentAppliedSha.TryGetValue(sha, out long exp) && exp > now)
                    return false;
                string key = MakeDedupeKey(localNodeId, sha);
                if (recentSeenHashes.TryGetValue(key, out long seenExp) && seenExp > now)
                    return false;
                recentSeenHashes[key] = now + AntiEchoWindowMs;
                recentAppliedSha[sha] = now + AntiEchoWindowMs;
                lastOriginDeviceId = localNodeId;
                lastSyncTimestampMs = utcMs;
            }

            long seq = Interlocked.Increment(ref seqCounter);
            string transferId = "clip-" + Guid.NewGuid().ToString("N")[..16];
            string stagedPath = Path.Combine(cacheDirectory, transferId + ".png");
            await File.WriteAllBytesAsync(stagedPath, pngBytes, ct).ConfigureAwait(false);

            var entry = new ClipboardHistoryEntry(
                Id: transferId,
                OriginDeviceId: localNodeId,
                OriginName: localName,
                Mime: "image/png",
                Sha256: sha,
                Preview: $"PNG Image ({pngBytes.Length / 1024} KB)",
                Text: null,
                ImageFilePath: stagedPath,
                SizeBytes: pngBytes.Length,
                TimestampMs: utcMs);
            AddHistoryLocked(entry);

            var offerMeta = RegisterBulkImageOffer?.Invoke(transferId, stagedPath);
            var wire = new ClipboardSyncWireMessage(
                OriginDeviceId: localNodeId,
                OriginName: localName,
                Seq: seq,
                Mime: "image/png",
                Sha256: sha,
                BulkTransferId: transferId,
                TotalBytes: pngBytes.Length,
                BulkHost: offerMeta?.BulkHost,
                BulkPort: offerMeta?.BulkPort ?? 0,
                Fingerprint: offerMeta?.Fingerprint,
                PushMode: false,
                TimestampMs: utcMs);
            if (BroadcastMessageAsync is not null)
                await BroadcastMessageAsync(wire, ct).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    public async Task<bool> TryHandleWireMessageAsync(ClipboardSyncWireMessage msg, string sourceNodeId, CancellationToken ct = default)
    {
        ClipboardSyncSettings cfg;
        lock (gate) cfg = settings;
        if (!cfg.Enabled)
            return false;

        string originId = string.IsNullOrWhiteSpace(msg.OriginDeviceId) ? sourceNodeId : msg.OriginDeviceId;
        if (string.Equals(originId, localNodeId, StringComparison.OrdinalIgnoreCase))
            return false; // Drop self-originated loopbacks

        long now = Environment.TickCount64;
        long utcMs = msg.TimestampMs > 0 ? msg.TimestampMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string dedupeKey = MakeDedupeKey(originId, msg.Sha256);

        lock (gate)
        {
            PruneExpiredLocked(now);
            if (recentSeenHashes.TryGetValue(dedupeKey, out long exp) && exp > now)
                return false;
            recentSeenHashes[dedupeKey] = now + AntiEchoWindowMs;
            if (!string.IsNullOrWhiteSpace(msg.Sha256))
                recentAppliedSha[msg.Sha256] = now + AntiEchoWindowMs;
            lastOriginDeviceId = originId;
            lastSyncTimestampMs = utcMs;
        }

        if (string.Equals(msg.Mime, "text/plain", StringComparison.OrdinalIgnoreCase) && msg.Text is not null)
        {
            if (Encoding.UTF8.GetByteCount(msg.Text) > WindowsClipboardWatcher.MaxTextBytes)
                return false;

            string actualSha = ComputeSha256Hex(Encoding.UTF8.GetBytes(msg.Text));
            lock (gate)
            {
                recentAppliedSha[actualSha] = now + AntiEchoWindowMs;
            }
            ApplyLocalText?.Invoke(msg.Text);

            string preview = msg.Text.ReplaceLineEndings(" ").Trim();
            if (preview.Length > 140) preview = preview[..140] + "…";
            var entry = new ClipboardHistoryEntry(
                Id: "clip-" + Interlocked.Increment(ref seqCounter),
                OriginDeviceId: originId,
                OriginName: string.IsNullOrWhiteSpace(msg.OriginName) ? originId : msg.OriginName!,
                Mime: "text/plain",
                Sha256: actualSha,
                Preview: preview,
                Text: msg.Text,
                ImageFilePath: null,
                SizeBytes: Encoding.UTF8.GetByteCount(msg.Text),
                TimestampMs: utcMs);
            AddHistoryLocked(entry);
            return true;
        }

        if (string.Equals(msg.Mime, "image/png", StringComparison.OrdinalIgnoreCase) && cfg.SyncImages)
        {
            if (msg.TotalBytes <= 0 || msg.TotalBytes > WindowsClipboardWatcher.MaxImageBytes || string.IsNullOrWhiteSpace(msg.BulkTransferId))
                return false;

            byte[]? pngBytes = null;
            if (!msg.PushMode && PullRemoteImageAsync is not null && !string.IsNullOrWhiteSpace(msg.BulkHost) && msg.BulkPort > 0)
            {
                pngBytes = await PullRemoteImageAsync(originId, msg.BulkTransferId!, msg.TotalBytes, msg.BulkHost, msg.BulkPort, msg.Fingerprint, ct).ConfigureAwait(false);
            }

            if (pngBytes is { Length: > 0 and <= WindowsClipboardWatcher.MaxImageBytes })
            {
                await ApplyReceivedImageBytesAsync(originId, msg.OriginName ?? originId, msg.BulkTransferId!, pngBytes, utcMs, ct).ConfigureAwait(false);
                return true;
            }
            return true;
        }

        return false;
    }

    public async Task ApplyReceivedImageBytesAsync(
        string originDeviceId,
        string originName,
        string transferId,
        byte[] pngBytes,
        long? timestampMs = null,
        CancellationToken ct = default)
    {
        if (pngBytes.Length == 0 || pngBytes.Length > WindowsClipboardWatcher.MaxImageBytes)
            return;

        string sha = ComputeSha256Hex(pngBytes);
        long now = Environment.TickCount64;
        long utcMs = timestampMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (gate)
        {
            PruneExpiredLocked(now);
            recentAppliedSha[sha] = now + AntiEchoWindowMs;
            recentSeenHashes[MakeDedupeKey(originDeviceId, sha)] = now + AntiEchoWindowMs;
            lastOriginDeviceId = originDeviceId;
            lastSyncTimestampMs = utcMs;
        }

        string safeId = BulkPathGuard.SanitizeItemName(transferId);
        string destPath = Path.Combine(cacheDirectory, safeId + ".png");
        await File.WriteAllBytesAsync(destPath, pngBytes, ct).ConfigureAwait(false);

        ApplyLocalPng?.Invoke(pngBytes);
        var entry = new ClipboardHistoryEntry(
            Id: safeId,
            OriginDeviceId: originDeviceId,
            OriginName: originName,
            Mime: "image/png",
            Sha256: sha,
            Preview: $"PNG Image ({pngBytes.Length / 1024} KB)",
            Text: null,
            ImageFilePath: destPath,
            SizeBytes: pngBytes.Length,
            TimestampMs: utcMs);
        AddHistoryLocked(entry);
    }

    public async Task<bool> PushManualAsync(ClipboardPushRequest req, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(req.HistoryItemId))
            return await PasteHistoryItemAsync(req.HistoryItemId!, rebroadcast: true, ct).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(req.Text))
        {
            ApplyLocalText?.Invoke(req.Text);
            return await OnLocalClipboardChangedAsync(req.Text, null, ct).ConfigureAwait(false);
        }
        return false;
    }

    public async Task<bool> PasteHistoryItemAsync(string itemId, bool rebroadcast = false, CancellationToken ct = default)
    {
        ClipboardHistoryEntry? match;
        lock (gate)
        {
            match = history.FirstOrDefault(h => string.Equals(h.Id, itemId, StringComparison.OrdinalIgnoreCase));
        }
        if (match is null)
            return false;

        long now = Environment.TickCount64;
        lock (gate) recentAppliedSha[match.Sha256] = now + AntiEchoWindowMs;

        if (match.Text is not null)
        {
            ApplyLocalText?.Invoke(match.Text);
            if (rebroadcast && BroadcastMessageAsync is not null)
            {
                var wire = new ClipboardSyncWireMessage(
                    OriginDeviceId: localNodeId,
                    OriginName: localName,
                    Seq: Interlocked.Increment(ref seqCounter),
                    Mime: "text/plain",
                    Sha256: match.Sha256,
                    Text: match.Text,
                    TimestampMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                await BroadcastMessageAsync(wire, ct).ConfigureAwait(false);
            }
            return true;
        }

        if (!string.IsNullOrWhiteSpace(match.ImageFilePath) && File.Exists(match.ImageFilePath))
        {
            byte[] png = await File.ReadAllBytesAsync(match.ImageFilePath, ct).ConfigureAwait(false);
            ApplyLocalPng?.Invoke(png);
            return true;
        }

        return false;
    }

    private void AddHistoryLocked(ClipboardHistoryEntry entry)
    {
        List<string> toDelete = [];
        lock (gate)
        {
            history.RemoveAll(h => string.Equals(h.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase) &&
                                   string.Equals(h.Mime, entry.Mime, StringComparison.OrdinalIgnoreCase));
            history.Insert(0, entry);
            int max = Math.Clamp(settings.MaxHistory, 5, 50);
            while (history.Count > max)
            {
                var evicted = history[^1];
                history.RemoveAt(history.Count - 1);
                if (!string.IsNullOrWhiteSpace(evicted.ImageFilePath))
                    toDelete.Add(evicted.ImageFilePath!);
            }
        }
        foreach (string p in toDelete)
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
        HistoryChanged?.Invoke(entry);
    }

    private void PruneExpiredLocked(long now)
    {
        if (recentSeenHashes.Count > 128)
        {
            foreach (var key in recentSeenHashes.Where(k => k.Value <= now).Select(k => k.Key).ToArray())
                recentSeenHashes.Remove(key);
        }
        if (recentAppliedSha.Count > 128)
        {
            foreach (var key in recentAppliedSha.Where(k => k.Value <= now).Select(k => k.Key).ToArray())
                recentAppliedSha.Remove(key);
        }
    }

    private void PruneOrphanCacheFiles()
    {
        try
        {
            DateTime cutoff = DateTime.UtcNow.AddDays(-2);
            foreach (string file in Directory.GetFiles(cacheDirectory, "*.png"))
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                    File.Delete(file);
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke("Clipboard cache cleanup warning: " + ex.Message);
        }
    }

    private static string MakeDedupeKey(string originDeviceId, string sha256)
        => originDeviceId.ToLowerInvariant() + "|" + sha256.ToLowerInvariant();

    public static string ComputeSha256Hex(ReadOnlySpan<byte> data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private ClipboardSyncSettings LoadSettings(string path)
    {
        try
        {
            if (File.Exists(path))
                return WireJson.Read<ClipboardSyncSettings>(File.ReadAllText(path)) ?? new ClipboardSyncSettings();
        }
        catch { }
        return new ClipboardSyncSettings();
    }

    private void SaveSettings()
    {
        try
        {
            File.WriteAllText(settingsPath, WireJson.String(settings));
        }
        catch (Exception ex)
        {
            Log?.Invoke("Failed to persist clipboard settings: " + ex.Message);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
    }
}
