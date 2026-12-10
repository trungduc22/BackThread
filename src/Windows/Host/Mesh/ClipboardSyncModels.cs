namespace BackThread.Host.Mesh;

public sealed record ClipboardSyncSettings(
    bool Enabled = true,
    bool SyncImages = true,
    int MaxHistory = 20);

public sealed record ClipboardHistoryEntry(
    string Id,
    string OriginDeviceId,
    string OriginName,
    string Mime,
    string Sha256,
    string Preview,
    string? Text,
    string? ImageFilePath,
    long SizeBytes,
    long TimestampMs);

public sealed record ClipboardSyncStatusSnapshot(
    bool Enabled,
    bool SyncImages,
    int HistoryCount,
    ClipboardHistoryEntry[] History,
    string? LastOriginDeviceId,
    long LastSyncTimestampMs);

public sealed record ClipboardSyncWireMessage(
    string OriginDeviceId,
    string? OriginName,
    long Seq,
    string Mime,
    string Sha256,
    string? Text = null,
    string? BulkTransferId = null,
    long TotalBytes = 0,
    string? BulkHost = null,
    int BulkPort = 0,
    string? Fingerprint = null,
    bool PushMode = false,
    long TimestampMs = 0);

public sealed record ClipboardSetRequest(
    bool? Enabled = null,
    bool? SyncImages = null);

public sealed record ClipboardPushRequest(
    string? Text = null,
    string? HistoryItemId = null);
