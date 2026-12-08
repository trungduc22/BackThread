using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using BackThread.Events;
using Windows.ApplicationModel;
using Windows.Storage.Streams;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace BackThread.Host;

public sealed record NotificationCollectorDiagnostics(
    string AccessStatus,
    bool CollectEnabled,
    bool HasPackageIdentity,
    long PollCount,
    long PublishedCount,
    string? LastError,
    string Guidance);

/// <summary>Reads Windows &amp; Phone Link toast notifications via UserNotificationListener (packaged) or wpndatabase.db fallback (unpackaged).</summary>
public sealed partial class NotificationCollector
{
    private readonly Dictionary<uint, long> publishedCreationTicks = [];
    private long lastWpnArrivalFileTime;
    private (long DbTicks, long DbLen, long WalTicks, long WalLen) lastWpnFileStamp;
    private long pollCount;
    private long publishedCount;
    private string? lastError;

    public string GetAccessStatus() =>
        OperatingSystem.IsWindows() ? GetWindowsAccessStatus() : "Unavailable";

    public Task<string> RequestAccessAsync() =>
        OperatingSystem.IsWindows() ? RequestWindowsAccessAsync() : Task.FromResult("Unavailable");

    public Task<int> CollectAsync(Func<CompanionEvent, CancellationToken, Task> publish, CancellationToken ct, HostConfig? config = null)
    {
        Interlocked.Increment(ref pollCount);
        return OperatingSystem.IsWindows() ? CollectWindowsAsync(publish, ct, config) : Task.FromResult(0);
    }

    public NotificationCollectorDiagnostics GetDiagnostics(bool collectEnabled)
    {
        bool packaged = OperatingSystem.IsWindows() && HasWindowsPackageIdentity();
        string status = GetAccessStatus();
        string guidance = !collectEnabled
            ? "Windows toast mirror is disabled in config (collectWindowsNotifications=false)."
            : !packaged
                ? "Unpackaged process using Windows notification DB fallback (wpndatabase.db); for native UserNotificationListener package via packaging/msix/Build-Msix.ps1."
                : status == "Allowed"
                    ? "Windows toast listener allowed and active."
                    : $"Listener status is '{status}'. Request consent interactively via Tray -> Notifications -> Request Permission.";

        return new(
            AccessStatus: packaged ? status : (collectEnabled ? "DatabaseFallback" : status),
            CollectEnabled: collectEnabled,
            HasPackageIdentity: packaged,
            PollCount: Interlocked.Read(ref pollCount),
            PublishedCount: Interlocked.Read(ref publishedCount),
            LastError: Volatile.Read(ref lastError),
            Guidance: guidance);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool HasWindowsPackageIdentity()
    {
        try
        {
            _ = Package.Current.Id;
            return true;
        }
        catch
        {
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string GetWindowsAccessStatus()
    {
        try { return UserNotificationListener.Current.GetAccessStatus().ToString(); }
        catch { return "Unavailable"; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<string> RequestWindowsAccessAsync()
    {
        try
        {
            var status = await UserNotificationListener.Current.RequestAccessAsync();
            return status.ToString();
        }
        catch (Exception ex)
        {
            return "Unavailable: " + ex.Message;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<int> CollectWindowsAsync(Func<CompanionEvent, CancellationToken, Task> publish, CancellationToken ct, HostConfig? config)
    {
        try
        {
            UserNotificationListenerAccessStatus access = UserNotificationListenerAccessStatus.Unspecified;
            try { access = UserNotificationListener.Current.GetAccessStatus(); } catch { }

            if (access != UserNotificationListenerAccessStatus.Allowed)
                return await CollectFromWindowsDatabaseAsync(publish, ct, config).ConfigureAwait(false);

            var listener = UserNotificationListener.Current;
            var notifications = await listener.GetNotificationsAsync(NotificationKinds.Toast);
            int count = 0;
            var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2);
            foreach (uint stale in publishedCreationTicks.Where(kv => kv.Value < cutoff.ToUnixTimeSeconds()).Select(kv => kv.Key).ToArray())
                publishedCreationTicks.Remove(stale);

            foreach (var n in notifications.OrderByDescending(n => n.CreationTime).Take(20))
            {
                ct.ThrowIfCancellationRequested();
                if (n.CreationTime < cutoff) continue;
                long createdSec = n.CreationTime.ToUnixTimeSeconds();
                if (publishedCreationTicks.TryGetValue(n.Id, out long prevSec) && prevSec == createdSec) continue;

                var binding = n.Notification.Visual.GetBinding(KnownNotificationBindings.ToastGeneric);
                if (binding is null) continue;
                var text = binding.GetTextElements().Select(t => t.Text).Where(t => !string.IsNullOrWhiteSpace(t)).ToArray();
                if (text.Length == 0) continue;

                string source = n.AppInfo?.AppUserModelId ?? "windows.notification";
                string appName = n.AppInfo?.DisplayInfo.DisplayName ?? source;
                if (IsSelfNotification(source, appName, text[0], null))
                    continue;
                if (IsBlockedSource(config, source, appName))
                    continue;
                if (config?.EnableHiberDeskBridge == true && HiberDeskApi.OwnsWindowsNotification(source, appName))
                    continue;

                IReadOnlyList<string> normalizedLines = text;
                if (IsPhoneLinkSource(source, null) && text.Length >= 2)
                {
                    appName = text[0].Trim();
                    normalizedLines = text.Skip(1).ToArray();
                }

                string? iconB64 = await TryReadBoundedLogoAsync(n.AppInfo, ct);
                var e = BuildCompanionEvent(n.Id, source, appName, normalizedLines, n.CreationTime, config, iconB64);
                await publish(e, ct);
                publishedCreationTicks[n.Id] = createdSec;
                Interlocked.Increment(ref publishedCount);
                count++;
            }
            Volatile.Write(ref lastError, null);
            return count;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Volatile.Write(ref lastError, ex.Message);
            return 0;
        }
    }

    private async Task<int> CollectFromWindowsDatabaseAsync(Func<CompanionEvent, CancellationToken, Task> publish, CancellationToken ct, HostConfig? config)
    {
        string dbSrc = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "Windows", "Notifications", "wpndatabase.db");
        if (!File.Exists(dbSrc))
            return 0;

        if (lastWpnArrivalFileTime == 0)
            lastWpnArrivalFileTime = DateTimeOffset.UtcNow.AddSeconds(-15).ToFileTime();

        var dbInfo = new FileInfo(dbSrc);
        var walInfo = new FileInfo(dbSrc + "-wal");
        var stamp = (
            dbInfo.Exists ? dbInfo.LastWriteTimeUtc.Ticks : 0,
            dbInfo.Exists ? dbInfo.Length : 0,
            walInfo.Exists ? walInfo.LastWriteTimeUtc.Ticks : 0,
            walInfo.Exists ? walInfo.Length : 0);
        if (stamp == lastWpnFileStamp)
            return 0;
        lastWpnFileStamp = stamp;

        string tempDir = Path.Combine(Path.GetTempPath(), $"BackThread-wpn-{Environment.ProcessId}");
        Directory.CreateDirectory(tempDir);
        string dbCopy = Path.Combine(tempDir, "wpndatabase.db");
        CopyLockedFile(dbSrc, dbCopy);
        CopyOptionalLockedFile(dbSrc + "-wal", dbCopy + "-wal");
        CopyOptionalLockedFile(dbSrc + "-shm", dbCopy + "-shm");

        var rows = new List<(long Id, string PrimaryId, long ArrivalFileTime, string PayloadXml)>();
        const int sqliteOpenReadOnly = 1;
        const int sqliteOk = 0;
        const int sqliteRow = 100;

        nint db = 0;
        nint stmt = 0;
        try
        {
            if (WinSqlite.sqlite3_open_v2(dbCopy, out db, sqliteOpenReadOnly, 0) != sqliteOk || db == 0)
                return 0;

            const string sql = """
                SELECT n.Id, h.PrimaryId, n.ArrivalTime, CAST(n.Payload AS TEXT)
                FROM Notification n
                JOIN NotificationHandler h ON n.HandlerId = h.RecordId
                WHERE n.Type = 'toast' AND n.ArrivalTime > ?1
                ORDER BY n.ArrivalTime ASC
                LIMIT 20
                """;
            if (WinSqlite.sqlite3_prepare_v2(db, sql, -1, out stmt, out _) != sqliteOk || stmt == 0)
                return 0;

            WinSqlite.sqlite3_bind_int64(stmt, 1, lastWpnArrivalFileTime);
            while (WinSqlite.sqlite3_step(stmt) == sqliteRow)
            {
                long id = WinSqlite.sqlite3_column_int64(stmt, 0);
                string primaryId = Marshal.PtrToStringUTF8(WinSqlite.sqlite3_column_text(stmt, 1)) ?? "windows.notification";
                long arrival = WinSqlite.sqlite3_column_int64(stmt, 2);
                string xml = Marshal.PtrToStringUTF8(WinSqlite.sqlite3_column_text(stmt, 3)) ?? "";
                rows.Add((id, primaryId, arrival, xml));
            }
        }
        finally
        {
            if (stmt != 0) WinSqlite.sqlite3_finalize(stmt);
            if (db != 0) WinSqlite.sqlite3_close_v2(db);
        }

        if (rows.Count == 0)
        {
            Volatile.Write(ref lastError, null);
            return 0;
        }

        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2);
        foreach (uint stale in publishedCreationTicks.Where(kv => kv.Value < cutoff.ToUnixTimeSeconds()).Select(kv => kv.Key).ToArray())
            publishedCreationTicks.Remove(stale);

        int count = 0;
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (row.ArrivalFileTime > lastWpnArrivalFileTime)
                lastWpnArrivalFileTime = row.ArrivalFileTime;

            DateTimeOffset createdUtc = row.ArrivalFileTime > 0
                ? DateTimeOffset.FromFileTime(row.ArrivalFileTime).ToUniversalTime()
                : DateTimeOffset.UtcNow;
            if (createdUtc < cutoff)
                continue;

            uint uid = unchecked((uint)row.Id);
            long createdSec = createdUtc.ToUnixTimeSeconds();
            if (publishedCreationTicks.TryGetValue(uid, out long prevSec) && prevSec == createdSec)
                continue;

            if (!TryParseWindowsToastXml(row.PrimaryId, row.PayloadXml, out string appName, out string title, out string body, out string? logoPath))
                continue;

            if (IsBlockedSource(config, row.PrimaryId, appName))
                continue;
            if (config?.EnableHiberDeskBridge == true && HiberDeskApi.OwnsWindowsNotification(row.PrimaryId, appName))
                continue;

            string? iconB64 = TryReadLogoFileBase64(logoPath);
            IReadOnlyList<string> lines = string.IsNullOrWhiteSpace(body) ? [title] : [title, body];
            var evt = BuildCompanionEvent(uid, row.PrimaryId, appName, lines, createdUtc, config, iconB64);
            await publish(evt, ct).ConfigureAwait(false);
            publishedCreationTicks[uid] = createdSec;
            Interlocked.Increment(ref publishedCount);
            count++;
        }

        Volatile.Write(ref lastError, null);
        return count;
    }

    internal static bool TryParseWindowsToastXml(
        string primaryId,
        string xml,
        out string appName,
        out string title,
        out string body,
        out string? logoPath)
    {
        appName = "";
        title = "";
        body = "";
        logoPath = null;

        if (string.IsNullOrWhiteSpace(xml))
            return false;

        try
        {
            var doc = XDocument.Parse(xml, LoadOptions.None);
            var toastEl = doc.Root;
            string? launch = toastEl?.Attribute("launch")?.Value;

            if (IsSelfNotification(primaryId, null, null, launch))
                return false;

            var texts = doc.Descendants("binding")
                .SelectMany(b => b.Elements("text"))
                .Select(e => e.Value.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();
            if (texts.Count == 0)
            {
                texts = doc.Descendants("text")
                    .Select(e => e.Value.Trim())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToList();
            }
            if (texts.Count == 0)
                return false;

            foreach (var img in doc.Descendants("image"))
            {
                string? placement = img.Attribute("placement")?.Value;
                string? src = img.Attribute("src")?.Value;
                if (string.IsNullOrWhiteSpace(src))
                    continue;
                if (string.Equals(placement, "appLogoOverride", StringComparison.OrdinalIgnoreCase) || logoPath is null)
                {
                    if (Uri.TryCreate(src, UriKind.Absolute, out var uri) && uri.IsFile)
                        logoPath = uri.LocalPath;
                    else if (File.Exists(src))
                        logoPath = src;
                }
            }

            bool isPhoneLink = IsPhoneLinkSource(primaryId, launch);
            if (isPhoneLink)
            {
                if (texts.Count >= 2)
                {
                    appName = texts[0];
                    title = texts[1];
                    body = texts.Count > 2 ? string.Join(" ", texts.Skip(2)) : "";
                }
                else
                {
                    appName = ExtractQueryParam(doc.Descendants("action").Select(a => a.Attribute("arguments")?.Value), "ToastNotificationAppName")
                        ?? "Phone Link";
                    title = texts[0];
                    body = "";
                }
            }
            else
            {
                appName = CleanAppNameFromPrimaryId(primaryId);
                if (texts.Count >= 2 && string.Equals(texts[0], appName, StringComparison.OrdinalIgnoreCase))
                {
                    appName = texts[0];
                    title = texts[1];
                    body = texts.Count > 2 ? string.Join(" ", texts.Skip(2)) : "";
                }
                else
                {
                    title = texts[0];
                    body = texts.Count > 1 ? string.Join(" ", texts.Skip(1)) : "";
                }
            }

            if (IsSelfNotification(primaryId, appName, title, launch))
                return false;

            return !string.IsNullOrWhiteSpace(title);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPhoneLinkSource(string? primaryId, string? launch) =>
        (!string.IsNullOrWhiteSpace(primaryId) && primaryId.Contains("YourPhone", StringComparison.OrdinalIgnoreCase))
        || (!string.IsNullOrWhiteSpace(launch) && launch.StartsWith("ms-phone:", StringComparison.OrdinalIgnoreCase));

    private static bool IsSelfNotification(string? primaryId, string? appName, string? title, string? launch)
    {
        if (!string.IsNullOrWhiteSpace(primaryId) && primaryId.Contains("backthread", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrWhiteSpace(launch) && launch.Contains("appId=backthread", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(appName?.Trim(), "BackThread", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(title?.Trim(), "BackThread", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static bool IsBlockedSource(HostConfig? config, string primaryId, string appName)
    {
        if (config?.BlockedSources is not { Length: > 0 } blocked)
            return false;
        foreach (string item in blocked)
        {
            if (string.IsNullOrWhiteSpace(item))
                continue;
            if (string.Equals(item, primaryId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(item, appName, StringComparison.OrdinalIgnoreCase)
                || primaryId.Contains(item, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string? ExtractQueryParam(IEnumerable<string?> inputs, string key)
    {
        string prefix = key + "=";
        foreach (string? raw in inputs)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            foreach (string part in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    string val = Uri.UnescapeDataString(part[prefix.Length..]).Trim();
                    if (!string.IsNullOrWhiteSpace(val))
                        return val;
                }
            }
        }
        return null;
    }

    private static string CleanAppNameFromPrimaryId(string primaryId)
    {
        if (string.IsNullOrWhiteSpace(primaryId))
            return "Windows";
        string cleaned = primaryId.Trim();
        int bangIdx = cleaned.IndexOf('!');
        if (bangIdx > 0)
            cleaned = cleaned[..bangIdx];
        if (cleaned.StartsWith("electron.app.", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned["electron.app.".Length..];
        int underIdx = cleaned.IndexOf('_');
        if (underIdx > 0)
            cleaned = cleaned[..underIdx];
        if (cleaned.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[..^4];
        int dotIdx = cleaned.LastIndexOf('.');
        if (dotIdx > 0 && dotIdx < cleaned.Length - 1 && cleaned.Contains("Microsoft.", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[(dotIdx + 1)..];
        return string.IsNullOrWhiteSpace(cleaned) ? "Windows" : cleaned;
    }

    private static void CopyLockedFile(string src, string dst)
    {
        using var inFs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var outFs = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None);
        inFs.CopyTo(outFs);
    }

    private static void CopyOptionalLockedFile(string src, string dst)
    {
        try
        {
            if (File.Exists(src))
                CopyLockedFile(src, dst);
            else if (File.Exists(dst))
                File.Delete(dst);
        }
        catch { }
    }

    private static string? TryReadLogoFileBase64(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return null;
            var info = new FileInfo(path);
            if (info.Length is <= 0 or > 16384)
                return null;
            byte[] bytes = File.ReadAllBytes(path);
            string b64 = Convert.ToBase64String(bytes);
            return b64.Length <= 24000 ? b64 : null;
        }
        catch
        {
            return null;
        }
    }

    private static partial class WinSqlite
    {
        [LibraryImport("winsqlite3.dll", StringMarshalling = StringMarshalling.Utf8)]
        internal static partial int sqlite3_open_v2(string filename, out nint ppDb, int flags, nint zVfs);

        [LibraryImport("winsqlite3.dll", StringMarshalling = StringMarshalling.Utf8)]
        internal static partial int sqlite3_prepare_v2(nint db, string zSql, int nByte, out nint ppStmt, out nint pzTail);

        [LibraryImport("winsqlite3.dll")]
        internal static partial int sqlite3_bind_int64(nint pStmt, int idx, long value);

        [LibraryImport("winsqlite3.dll")]
        internal static partial int sqlite3_step(nint pStmt);

        [LibraryImport("winsqlite3.dll")]
        internal static partial long sqlite3_column_int64(nint pStmt, int iCol);

        [LibraryImport("winsqlite3.dll")]
        internal static partial nint sqlite3_column_text(nint pStmt, int iCol);

        [LibraryImport("winsqlite3.dll")]
        internal static partial int sqlite3_finalize(nint pStmt);

        [LibraryImport("winsqlite3.dll")]
        internal static partial int sqlite3_close_v2(nint db);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<string?> TryReadBoundedLogoAsync(AppInfo? appInfo, CancellationToken ct)
    {
        if (appInfo is null) return null;
        try
        {
            var streamRef = appInfo.DisplayInfo.GetLogo(new Windows.Foundation.Size(64, 64));
            if (streamRef is null) return null;
            using IRandomAccessStreamWithContentType stream = await streamRef.OpenReadAsync();
            if (stream.Size is 0 or > 16384) return null;
            byte[] bytes = new byte[(int)stream.Size];
            using var netStream = stream.AsStreamForRead();
            int offset = 0;
            while (offset < bytes.Length)
            {
                int read = await netStream.ReadAsync(bytes.AsMemory(offset, bytes.Length - offset), ct);
                if (read == 0) break;
                offset += read;
            }
            if (offset == 0) return null;
            string b64 = Convert.ToBase64String(bytes, 0, offset);
            return b64.Length <= 24000 ? b64 : null;
        }
        catch
        {
            return null;
        }
    }

    internal static CompanionEvent BuildCompanionEvent(
        uint notificationId,
        string source,
        string appName,
        IReadOnlyList<string> textLines,
        DateTimeOffset createdUtc,
        HostConfig? config,
        string? iconBase64 = null)
    {
        long createdSec = createdUtc.ToUnixTimeSeconds();
        string safeSource = string.IsNullOrWhiteSpace(source) ? "windows.notification" : source;
        string safeApp = string.IsNullOrWhiteSpace(appName) ? safeSource : appName;
        string title = textLines.Count > 0 ? textLines[0] : "Windows Notification";
        string body = textLines.Count > 1 ? string.Join(" ", textLines.Skip(1)) : "";
        int priority = DeterminePriority(safeSource, safeApp, config);
        return new CompanionEvent(
            Id: "win-" + notificationId + "-" + createdSec,
            Source: safeSource[..Math.Min(safeSource.Length, 128)],
            Title: title[..Math.Min(title.Length, 256)],
            Body: body[..Math.Min(body.Length, 2048)],
            Priority: priority,
            ExpiresUtc: createdUtc.AddMinutes(2),
            Sensitive: config?.HideSensitive ?? true,
            AppName: safeApp[..Math.Min(safeApp.Length, 128)],
            Category: "windows.toast",
            IconBase64: iconBase64 is { Length: <= 24000 } ? iconBase64 : null,
            CreatedUtc: createdUtc,
            FullscreenEligible: false,
            Style: priority >= 3 ? "beacon" : "standard");
    }

    internal static int DeterminePriority(string source, string appName, HostConfig? config)
    {
        if (config != null)
        {
            if (config.CriticalNotificationSources.Any(s => string.Equals(s, source, StringComparison.OrdinalIgnoreCase) || string.Equals(s, appName, StringComparison.OrdinalIgnoreCase)))
                return 3;
            if (config.HighNotificationSources.Any(s => string.Equals(s, source, StringComparison.OrdinalIgnoreCase) || string.Equals(s, appName, StringComparison.OrdinalIgnoreCase)))
                return 2;
        }
        return 1;
    }
}
