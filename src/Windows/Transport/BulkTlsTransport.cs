using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace BackThread.Transport;

public sealed record BulkDragItemManifest(
    int Index,
    string Name,
    bool IsDirectory,
    long Size,
    long ModifiedUnixMs);

public sealed record BulkDragOfferManifest(
    string TransferId,
    string SourceNodeId,
    string TargetNodeId,
    string BulkHost,
    int BulkPort,
    string Fingerprint,
    string Mode, // "speculative" | "promise"
    long TotalBytes,
    BulkDragItemManifest[] Items);

public sealed record BulkTransferProgress(
    string TransferId,
    string ItemName,
    long BytesTransferred,
    long TotalBytes,
    bool Completed,
    bool Cancelled,
    string? Sha256Hex = null,
    string? DestinationPath = null,
    string? Error = null);

/// <summary>
/// Strict path sanitizer for streaming directory extraction across OSes (Windows &lt;-&gt; macOS).
/// Blocks traversal (<c>..</c>), absolute paths, drive prefixes, null/control bytes, and Windows reserved device names.
/// </summary>
public static class BulkPathGuard
{
    private static readonly HashSet<string> WindowsReserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string SanitizeItemName(string rawName)
    {
        string trimmed = (rawName ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 240)
            throw new InvalidDataException("Invalid item name length.");
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains(':') || trimmed.Contains('\0'))
            throw new InvalidDataException($"Illegal characters in item name '{trimmed}'.");
        ValidateSegment(trimmed);
        return trimmed;
    }

    public static string ValidateRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.Length > 1024)
            throw new InvalidDataException("Invalid relative path length.");
        if (relativePath.StartsWith('/') || relativePath.StartsWith('\\') || relativePath.Contains('\0') || relativePath.Contains(':'))
            throw new InvalidDataException($"Absolute or illegal relative path '{relativePath}'.");

        string normalized = relativePath.Replace('\\', '/');
        string[] segments = normalized.Split('/', StringSplitOptions.None);
        if (segments.Length == 0 || segments.Length > 64)
            throw new InvalidDataException("Excessive directory depth.");

        foreach (string seg in segments)
            ValidateSegment(seg);

        return string.Join('/', segments);
    }

    public static string ResolveUnderRoot(string rootDirectory, string relativePath)
    {
        string safeRel = ValidateRelativePath(relativePath);
        string fullRoot = Path.GetFullPath(rootDirectory);
        string combined = Path.GetFullPath(Path.Combine(fullRoot, safeRel.Replace('/', Path.DirectorySeparatorChar)));
        string prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException($"Path escapes destination root: '{relativePath}'.");
        return combined;
    }

    private static void ValidateSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment) || segment is "." or "..")
            throw new InvalidDataException($"Illegal path segment '{segment}'.");
        if (segment.EndsWith('.') || segment.EndsWith(' '))
            throw new InvalidDataException($"Illegal trailing dot/space in segment '{segment}'.");
        foreach (char c in segment)
        {
            if (c < 0x20 || c is '<' or '>' or '"' or '|' or '?' or '*' or ':')
                throw new InvalidDataException($"Illegal character in path segment '{segment}'.");
        }
        int dot = segment.IndexOf('.');
        string stem = dot >= 0 ? segment[..dot] : segment;
        if (WindowsReserved.Contains(stem))
            throw new InvalidDataException($"Reserved Windows device name in path segment '{segment}'.");
    }
}

/// <summary>
/// Binary chunk &amp; streaming-directory framing over a dedicated QoS-isolated pinned TLS socket.
/// Zero temp zip files on disk; incremental SHA-256 verification on every file and overall stream.
/// </summary>
public static class BulkStreamProtocol
{
    public const long SpeculativeThresholdBytes = 25L * 1024 * 1024;
    public const int ChunkSize = 64 * 1024;
    public const int MaxChunkSize = 256 * 1024;

    public const byte KindData = 0x01;
    public const byte KindEnd = 0x02;
    public const byte KindError = 0x03;
    public const byte KindDirEntry = 0x10;
    public const byte KindFileEntryBegin = 0x11;
    public const byte KindFileEntryEnd = 0x12;

    /// <summary>Smart Hybrid timing decision: &lt;= 25 MiB regular files only => speculative; &gt; 25 MiB or any directory => promise.</summary>
    public static string ClassifyTransferMode(IReadOnlyList<BulkDragItemManifest> items)
    {
        if (items.Count == 0) return "promise";
        long total = 0;
        foreach (var item in items)
        {
            if (item.IsDirectory) return "promise";
            if (item.Size < 0) return "promise";
            total += item.Size;
            if (total > SpeculativeThresholdBytes) return "promise";
        }
        return "speculative";
    }

    public static (BulkDragItemManifest[] Items, long TotalBytes, string Mode) InspectLocalPaths(IReadOnlyList<string> paths)
    {
        var (items, _, total, mode) = InspectLocalPathsWithResolved(paths);
        return (items, total, mode);
    }

    public static (BulkDragItemManifest[] Items, string[] ResolvedPaths, long TotalBytes, string Mode) InspectLocalPathsWithResolved(IReadOnlyList<string> paths)
    {
        var items = new List<BulkDragItemManifest>(paths.Count);
        var resolvedPaths = new List<string>(paths.Count);
        long total = 0;
        int idx = 0;
        foreach (string rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            string full = Path.GetFullPath(rawPath);
            if (File.Exists(full))
            {
                var fi = new FileInfo(full);
                long size = fi.Length;
                total += size;
                items.Add(new BulkDragItemManifest(idx++, BulkPathGuard.SanitizeItemName(fi.Name), false, size,
                    new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds()));
                resolvedPaths.Add(full);
            }
            else if (Directory.Exists(full))
            {
                var di = new DirectoryInfo(full);
                items.Add(new BulkDragItemManifest(idx++, BulkPathGuard.SanitizeItemName(di.Name), true, 0,
                    new DateTimeOffset(di.LastWriteTimeUtc).ToUnixTimeMilliseconds()));
                resolvedPaths.Add(full);
            }
        }
        var arr = items.ToArray();
        return (arr, resolvedPaths.ToArray(), total, ClassifyTransferMode(arr));
    }

    public static async Task<string> WriteFileAsync(
        Stream tlsStream,
        string sourceFilePath,
        Action<long>? onBytesWritten,
        CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
        long totalSent = 0;
        try
        {
            await using var fs = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                ChunkSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            while (true)
            {
                int read = await fs.ReadAsync(buffer.AsMemory(0, ChunkSize), ct);
                if (read <= 0) break;
                sha.AppendData(buffer, 0, read);
                await WritePacketAsync(tlsStream, KindData, buffer.AsMemory(0, read), ct);
                totalSent += read;
                onBytesWritten?.Invoke(totalSent);
            }

            byte[] digest = sha.GetHashAndReset();
            await WritePacketAsync(tlsStream, KindEnd, digest, ct);
            await tlsStream.FlushAsync(ct);
            return Convert.ToHexString(digest).ToLowerInvariant();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static async Task<string> ReadFileAsync(
        Stream tlsStream,
        string destinationFilePath,
        Action<long>? onBytesRead,
        CancellationToken ct)
    {
        string? parent = Path.GetDirectoryName(Path.GetFullPath(destinationFilePath));
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        string tempPath = destinationFilePath + ".btpart-" + Guid.NewGuid().ToString("N")[..8];
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long totalRead = 0;
        byte[]? verifiedDigest = null;
        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                ChunkSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                while (true)
                {
                    var (kind, payload) = await ReadPacketAsync(tlsStream, ct);
                    if (kind == KindData)
                    {
                        sha.AppendData(payload);
                        await fs.WriteAsync(payload, ct);
                        totalRead += payload.Length;
                        onBytesRead?.Invoke(totalRead);
                    }
                    else if (kind == KindEnd)
                    {
                        if (payload.Length != 32)
                            throw new InvalidDataException("Invalid SHA-256 trailer length.");
                        byte[] actual = sha.GetHashAndReset();
                        if (!CryptographicOperations.FixedTimeEquals(actual, payload))
                            throw new InvalidDataException("SHA-256 verification failed for transferred file.");
                        await fs.FlushAsync(ct);
                        verifiedDigest = actual;
                        break;
                    }
                    else if (kind == KindError)
                    {
                        throw new IOException("Remote bulk sender error: " + Encoding.UTF8.GetString(payload));
                    }
                    else
                    {
                        throw new InvalidDataException($"Unexpected bulk packet kind 0x{kind:X2} in file stream.");
                    }
                }
            }

            if (verifiedDigest is null)
                throw new EndOfStreamException("Bulk file stream ended before SHA-256 verification trailer.");

            File.Move(tempPath, destinationFilePath, overwrite: true);
            return Convert.ToHexString(verifiedDigest).ToLowerInvariant();
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Streams an entire directory tree on the fly directly from disk to TLS (zero temporary zip/tar on disk!).
    /// Skips reparse points/symlinks to prevent symlink escape attacks.
    /// </summary>
    public static async Task<string> WriteDirectoryStreamAsync(
        Stream tlsStream,
        string sourceDirectoryPath,
        Action<long>? onBytesWritten,
        CancellationToken ct)
    {
        string rootFull = Path.GetFullPath(sourceDirectoryPath);
        if (!Directory.Exists(rootFull))
            throw new DirectoryNotFoundException(rootFull);

        using var overallSha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
        long totalSent = 0;

        try
        {
            var stack = new Stack<string>();
            stack.Push(rootFull);

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string currentDir = stack.Pop();

                var subDirs = Directory.GetDirectories(currentDir);
                Array.Sort(subDirs, StringComparer.Ordinal);
                for (int i = subDirs.Length - 1; i >= 0; i--)
                {
                    var di = new DirectoryInfo(subDirs[i]);
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                    string rel = BulkPathGuard.ValidateRelativePath(Path.GetRelativePath(rootFull, subDirs[i]));
                    byte[] relUtf8 = Encoding.UTF8.GetBytes(rel);
                    byte[] dirPayload = new byte[4 + relUtf8.Length];
                    BinaryPrimitives.WriteUInt32LittleEndian(dirPayload.AsSpan(0, 4), (uint)relUtf8.Length);
                    relUtf8.CopyTo(dirPayload.AsSpan(4));
                    overallSha.AppendData(dirPayload);
                    await WritePacketAsync(tlsStream, KindDirEntry, dirPayload, ct);
                    stack.Push(subDirs[i]);
                }

                var files = Directory.GetFiles(currentDir);
                Array.Sort(files, StringComparer.Ordinal);
                foreach (string filePath in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var fi = new FileInfo(filePath);
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                    string rel = BulkPathGuard.ValidateRelativePath(Path.GetRelativePath(rootFull, filePath));
                    byte[] relUtf8 = Encoding.UTF8.GetBytes(rel);
                    byte[] hdr = new byte[4 + 8 + 8 + relUtf8.Length];
                    BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0, 4), (uint)relUtf8.Length);
                    BinaryPrimitives.WriteUInt64LittleEndian(hdr.AsSpan(4, 8), (ulong)fi.Length);
                    BinaryPrimitives.WriteInt64LittleEndian(hdr.AsSpan(12, 8), new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds());
                    relUtf8.CopyTo(hdr.AsSpan(20));

                    overallSha.AppendData(hdr);
                    await WritePacketAsync(tlsStream, KindFileEntryBegin, hdr, ct);

                    using var fileSha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    await using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                        ChunkSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        while (true)
                        {
                            int read = await fs.ReadAsync(buffer.AsMemory(0, ChunkSize), ct);
                            if (read <= 0) break;
                            fileSha.AppendData(buffer, 0, read);
                            overallSha.AppendData(buffer, 0, read);
                            await WritePacketAsync(tlsStream, KindData, buffer.AsMemory(0, read), ct);
                            totalSent += read;
                            onBytesWritten?.Invoke(totalSent);
                        }
                    }

                    byte[] fileDigest = fileSha.GetHashAndReset();
                    overallSha.AppendData(fileDigest);
                    await WritePacketAsync(tlsStream, KindFileEntryEnd, fileDigest, ct);
                }
            }

            byte[] overallDigest = overallSha.GetHashAndReset();
            await WritePacketAsync(tlsStream, KindEnd, overallDigest, ct);
            await tlsStream.FlushAsync(ct);
            return Convert.ToHexString(overallDigest).ToLowerInvariant();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Extracts a streaming directory archive directly to <paramref name="destinationDirectory"/> with zero temp zip on disk,
    /// enforcing strict path traversal protection and per-file + overall SHA-256 verification.
    /// </summary>
    public static async Task<string> ReadDirectoryStreamAsync(
        Stream tlsStream,
        string destinationDirectory,
        Action<long>? onBytesRead,
        CancellationToken ct)
    {
        string rootFull = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(rootFull);

        using var overallSha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        FileStream? activeFile = null;
        string? activeTempPath = null;
        string? activeFinalPath = null;
        long activeMtimeMs = 0;
        IncrementalHash? activeFileSha = null;
        long totalRead = 0;

        try
        {
            while (true)
            {
                var (kind, payload) = await ReadPacketAsync(tlsStream, ct);
                if (kind == KindDirEntry)
                {
                    if (activeFile is not null || payload.Length < 4)
                        throw new InvalidDataException("Malformed directory entry.");
                    uint nameLen = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(0, 4));
                    if (payload.Length != 4 + nameLen)
                        throw new InvalidDataException("Invalid directory entry length.");
                    string rel = Encoding.UTF8.GetString(payload, 4, (int)nameLen);
                    string targetDir = BulkPathGuard.ResolveUnderRoot(rootFull, rel);
                    Directory.CreateDirectory(targetDir);
                    overallSha.AppendData(payload);
                }
                else if (kind == KindFileEntryBegin)
                {
                    if (activeFile is not null || payload.Length < 20)
                        throw new InvalidDataException("Malformed file entry header.");
                    uint nameLen = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(0, 4));
                    activeMtimeMs = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(12, 8));
                    if (payload.Length != 20 + nameLen)
                        throw new InvalidDataException("Invalid file entry header length.");
                    string rel = Encoding.UTF8.GetString(payload, 20, (int)nameLen);
                    activeFinalPath = BulkPathGuard.ResolveUnderRoot(rootFull, rel);
                    string? parent = Path.GetDirectoryName(activeFinalPath);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);
                    activeTempPath = activeFinalPath + ".btpart-" + Guid.NewGuid().ToString("N")[..8];
                    activeFile = new FileStream(activeTempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        ChunkSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    activeFileSha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    overallSha.AppendData(payload);
                }
                else if (kind == KindData)
                {
                    if (activeFile is null || activeFileSha is null)
                        throw new InvalidDataException("Received file data outside of an active file entry.");
                    activeFileSha.AppendData(payload);
                    overallSha.AppendData(payload);
                    await activeFile.WriteAsync(payload, ct);
                    totalRead += payload.Length;
                    onBytesRead?.Invoke(totalRead);
                }
                else if (kind == KindFileEntryEnd)
                {
                    if (activeFile is null || activeFileSha is null || activeTempPath is null || activeFinalPath is null || payload.Length != 32)
                        throw new InvalidDataException("Malformed file entry end.");
                    byte[] actualFileHash = activeFileSha.GetHashAndReset();
                    activeFileSha.Dispose();
                    activeFileSha = null;
                    await activeFile.FlushAsync(ct);
                    await activeFile.DisposeAsync();
                    activeFile = null;

                    if (!CryptographicOperations.FixedTimeEquals(actualFileHash, payload))
                    {
                        try { File.Delete(activeTempPath); } catch { }
                        throw new InvalidDataException($"Per-file SHA-256 mismatch for '{Path.GetFileName(activeFinalPath)}'.");
                    }
                    overallSha.AppendData(payload);
                    File.Move(activeTempPath, activeFinalPath, overwrite: true);
                    if (activeMtimeMs > 0)
                    {
                        try { File.SetLastWriteTimeUtc(activeFinalPath, DateTimeOffset.FromUnixTimeMilliseconds(activeMtimeMs).UtcDateTime); } catch { }
                    }
                    activeTempPath = null;
                    activeFinalPath = null;
                }
                else if (kind == KindEnd)
                {
                    if (activeFile is not null || payload.Length != 32)
                        throw new InvalidDataException("Incomplete directory stream before END trailer.");
                    byte[] actualOverall = overallSha.GetHashAndReset();
                    if (!CryptographicOperations.FixedTimeEquals(actualOverall, payload))
                        throw new InvalidDataException("Overall directory stream SHA-256 mismatch.");
                    return Convert.ToHexString(actualOverall).ToLowerInvariant();
                }
                else if (kind == KindError)
                {
                    throw new IOException("Remote bulk sender error: " + Encoding.UTF8.GetString(payload));
                }
                else
                {
                    throw new InvalidDataException($"Unexpected bulk packet kind 0x{kind:X2} in directory stream.");
                }
            }
        }
        finally
        {
            if (activeFile is not null)
            {
                try { await activeFile.DisposeAsync(); } catch { }
            }
            activeFileSha?.Dispose();
            if (activeTempPath is not null)
            {
                try { if (File.Exists(activeTempPath)) File.Delete(activeTempPath); } catch { }
            }
        }
    }

    public static async ValueTask WritePacketAsync(Stream stream, byte kind, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (payload.Length > MaxChunkSize)
            throw new InvalidDataException("Bulk packet exceeds maximum chunk size.");
        byte[] header = ArrayPool<byte>.Shared.Rent(5);
        try
        {
            header[0] = kind;
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(1, 4), (uint)payload.Length);
            await stream.WriteAsync(header.AsMemory(0, 5), ct);
            if (!payload.IsEmpty)
                await stream.WriteAsync(payload, ct);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(header);
        }
    }

    public static async ValueTask<(byte Kind, byte[] Payload)> ReadPacketAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = ArrayPool<byte>.Shared.Rent(5);
        byte kind;
        uint len;
        try
        {
            await stream.ReadExactlyAsync(header.AsMemory(0, 5), ct);
            kind = header[0];
            len = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(1, 4));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(header);
        }
        if (len > MaxChunkSize)
            throw new InvalidDataException($"Bulk packet length {len} exceeds limit {MaxChunkSize}.");
        byte[] payload = len == 0 ? [] : new byte[len];
        if (len > 0)
            await stream.ReadExactlyAsync(payload, ct);
        return (kind, payload);
    }
}

/// <summary>
/// Dedicated QoS-isolated pinned-TLS Bulk Server (reusing the same server certificate &amp; session key)
/// so multi-GB file drags NEVER starve low-latency KVM input or audio on the control TLS stream.
/// </summary>
public sealed class BulkTlsServer : IAsyncDisposable
{
    private sealed record OfferedTransfer(string TransferId, string[] SourcePaths, BulkDragItemManifest[] Items, long ExpiresUnixMs);

    private readonly X509Certificate2 certificate;
    private readonly byte[] sessionKey;
    private readonly IPAddress bindAddress;
    private readonly int preferredPort;
    private readonly int? avoidPort;
    private readonly ConcurrentDictionary<string, OfferedTransfer> offers = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim slots = new(4, 4);
    private readonly CancellationTokenSource stop = new();
    private TcpListener? listener;
    private Task? acceptLoop;

    public int Port => listener is not null ? ((IPEndPoint)listener.LocalEndpoint).Port : 0;
    public Func<string, int, bool, Stream, CancellationToken, Task>? OnIncomingPushAsync { get; set; }
    /// <summary>
    /// Optional per-device session key resolver so a Peer node can authenticate Bulk TLS pull requests
    /// from its paired Master (using the Master's 32-byte key) as well as local Master clients.
    /// </summary>
    public Func<string?, byte[]?>? SessionKeyResolver { get; set; }
    public event Action<string>? Log;

    public BulkTlsServer(
        X509Certificate2 certificate,
        byte[] sessionKey,
        int preferredPort,
        IPAddress? bindAddress = null,
        int? avoidPort = null)
    {
        this.certificate = certificate;
        this.sessionKey = sessionKey;
        this.preferredPort = preferredPort;
        this.bindAddress = bindAddress ?? IPAddress.Any;
        this.avoidPort = avoidPort;
    }

    public void Start()
    {
        if (acceptLoop is not null) return;

        int[] candidates = preferredPort > 0
            ? (avoidPort == preferredPort
                ? [preferredPort + 1, preferredPort + 2, 0]
                : [preferredPort, preferredPort + 1, 0])
            : [0];

        Exception? lastError = null;
        foreach (int candidate in candidates)
        {
            if (candidate > 65535) continue;
            var l = new TcpListener(bindAddress, candidate);
            try
            {
                l.Start(8);
                listener = l;
                break;
            }
            catch (SocketException ex)
            {
                lastError = ex;
                try { l.Stop(); } catch { }
            }
        }

        if (listener is null)
            throw new IOException("Unable to bind Bulk TLS listener", lastError);

        acceptLoop = Task.Run(() => AcceptLoopAsync(stop.Token));
        Log?.Invoke($"Bulk TLS listener active on {bindAddress}:{Port}");
    }

    public BulkDragOfferManifest RegisterOffer(
        string transferId,
        string sourceNodeId,
        string targetNodeId,
        string bulkHost,
        string fingerprint,
        IReadOnlyList<string> sourcePaths)
    {
        PruneExpiredOffers();
        var (items, resolvedPaths, totalBytes, mode) = BulkStreamProtocol.InspectLocalPathsWithResolved(sourcePaths);
        offers[transferId] = new OfferedTransfer(transferId, resolvedPaths, items, DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeMilliseconds());
        return new BulkDragOfferManifest(transferId, sourceNodeId, targetNodeId, bulkHost, Port, fingerprint, mode, totalBytes, items);
    }

    public void CancelOffer(string transferId) => offers.TryRemove(transferId, out _);

    private void PruneExpiredOffers()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var kv in offers)
        {
            if (kv.Value.ExpiresUnixMs < now)
                offers.TryRemove(kv.Key, out _);
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener is not null)
        {
            TcpClient? tcp = null;
            try
            {
                tcp = await listener.AcceptTcpClientAsync(ct);
                tcp.NoDelay = true;
                if (!await slots.WaitAsync(0, ct))
                {
                    tcp.Dispose();
                    continue;
                }
                var captured = tcp;
                tcp = null;
                _ = Task.Run(() => HandleClientWrapperAsync(captured, ct), CancellationToken.None);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { tcp?.Dispose(); break; }
            catch (ObjectDisposedException) { tcp?.Dispose(); break; }
            catch (Exception ex)
            {
                tcp?.Dispose();
                Log?.Invoke("Bulk TLS accept error: " + ex.Message);
                try { await Task.Delay(200, ct); } catch { break; }
            }
        }
    }

    private async Task HandleClientWrapperAsync(TcpClient tcp, CancellationToken ct)
    {
        try { await HandleClientAsync(tcp, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log?.Invoke("Bulk TLS session error: " + ex.Message);
        }
        finally
        {
            tcp.Dispose();
            slots.Release();
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
        using (var authTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            authTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, authTimeout.Token);

            var firstFrame = await Wire.ReadAsync(ssl, authTimeout.Token);
            string? remoteDeviceId = null;
            if (firstFrame.Channel == LogicalChannel.Control)
            {
                var firstMsg = Message.Decode(firstFrame.Payload);
                if (firstMsg.Body.TryGetProperty("deviceId", out var didEl) && didEl.ValueKind == System.Text.Json.JsonValueKind.String)
                    remoteDeviceId = didEl.GetString();
            }
            byte[] authKey = SessionKeyResolver?.Invoke(remoteDeviceId) is { Length: 32 } resolved ? resolved : sessionKey;
            await Authentication.ClientFromChallengeAsync(ssl, firstFrame, authKey, authTimeout.Token);
        }

        var reqFrame = await Wire.ReadAsync(ssl, ct);
        if (reqFrame.Channel != LogicalChannel.Control)
            throw new InvalidDataException("Expected bulk request on control channel.");
        var req = Message.Decode(reqFrame.Payload);

        if (req.Type == "bulk.pull")
        {
            string transferId = req.Body.GetProperty("transferId").GetString() ?? "";
            int itemIndex = req.Body.TryGetProperty("itemIndex", out var idxEl) && idxEl.TryGetInt32(out int i) ? i : 0;
            if (!offers.TryGetValue(transferId, out var offer) || itemIndex < 0 || itemIndex >= offer.Items.Length || itemIndex >= offer.SourcePaths.Length)
            {
                await Wire.WriteAsync(ssl, new(LogicalChannel.Control, 1, 0,
                    Message.Create("error", WireJson.Object(("error", "Unknown or expired bulk transfer offer")), replyTo: req.Id).Encode()), ct);
                return;
            }

            var item = offer.Items[itemIndex];
            string sourcePath = offer.SourcePaths[itemIndex];
            await Wire.WriteAsync(ssl, new(LogicalChannel.Control, 1, 0,
                Message.Create("bulk.ready", WireJson.Object(
                    ("transferId", transferId),
                    ("itemIndex", itemIndex),
                    ("name", item.Name),
                    ("isDirectory", item.IsDirectory),
                    ("size", item.Size)), replyTo: req.Id).Encode()), ct);

            try
            {
                if (item.IsDirectory)
                    await BulkStreamProtocol.WriteDirectoryStreamAsync(ssl, sourcePath, null, ct);
                else
                    await BulkStreamProtocol.WriteFileAsync(ssl, sourcePath, null, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                try
                {
                    await BulkStreamProtocol.WritePacketAsync(ssl, BulkStreamProtocol.KindError, Encoding.UTF8.GetBytes(ex.Message), CancellationToken.None);
                }
                catch { }
                throw;
            }
        }
        else if (req.Type == "bulk.push")
        {
            string transferId = req.Body.GetProperty("transferId").GetString() ?? "";
            int itemIndex = req.Body.TryGetProperty("itemIndex", out var idxEl) && idxEl.TryGetInt32(out int i) ? i : 0;
            bool isDirectory = req.Body.TryGetProperty("isDirectory", out var dirEl) && dirEl.GetBoolean();
            if (OnIncomingPushAsync is null)
            {
                await Wire.WriteAsync(ssl, new(LogicalChannel.Control, 1, 0,
                    Message.Create("error", WireJson.Object(("error", "Bulk push handler not enabled")), replyTo: req.Id).Encode()), ct);
                return;
            }
            await Wire.WriteAsync(ssl, new(LogicalChannel.Control, 1, 0,
                Message.Create("bulk.ready", WireJson.Object(("transferId", transferId), ("itemIndex", itemIndex)), replyTo: req.Id).Encode()), ct);
            await OnIncomingPushAsync(transferId, itemIndex, isDirectory, ssl, ct);
        }
        else
        {
            await Wire.WriteAsync(ssl, new(LogicalChannel.Control, 1, 0,
                Message.Create("error", WireJson.Object(("error", "Unsupported bulk command")), replyTo: req.Id).Encode()), ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { listener?.Stop(); } catch { }
        if (acceptLoop is not null)
        {
            try { await acceptLoop; } catch { }
        }
        slots.Dispose();
        stop.Dispose();
    }
}

public static class BulkTlsClient
{
    public static async Task<string> PullItemAsync(
        string host,
        int bulkPort,
        string expectedFingerprintHex,
        byte[] sessionKey,
        string deviceId,
        string deviceName,
        string transferId,
        int itemIndex,
        bool isDirectory,
        string destinationPath,
        Action<long>? onProgress,
        CancellationToken ct)
    {
        var (tcp, ssl) = await LanTlsServer.ConnectPinnedClientAsync(host, bulkPort, expectedFingerprintHex, ct);
        await using var _ = ssl;
        using var __ = tcp;

        await LanTlsServer.AuthenticatePeerClientAsync(ssl, sessionKey, deviceId, deviceName, "windows", ct);

        string reqId = Guid.NewGuid().ToString("N");
        await Wire.WriteAsync(ssl, new(LogicalChannel.Control, 1, 0,
            Message.Create("bulk.pull", WireJson.Object(
                ("transferId", transferId),
                ("itemIndex", itemIndex)), id: reqId).Encode()), ct);

        var replyFrame = await Wire.ReadAsync(ssl, ct);
        var reply = Message.Decode(replyFrame.Payload);
        if (reply.Type != "bulk.ready")
        {
            string err = reply.Body.TryGetProperty("error", out var e) ? e.GetString() ?? "Bulk pull rejected" : "Bulk pull rejected";
            throw new IOException(err);
        }

        return isDirectory
            ? await BulkStreamProtocol.ReadDirectoryStreamAsync(ssl, destinationPath, onProgress, ct)
            : await BulkStreamProtocol.ReadFileAsync(ssl, destinationPath, onProgress, ct);
    }

    public static async Task<string> PushItemAsync(
        string host,
        int bulkPort,
        string expectedFingerprintHex,
        byte[] sessionKey,
        string deviceId,
        string deviceName,
        string transferId,
        int itemIndex,
        bool isDirectory,
        string sourcePath,
        Action<long>? onProgress,
        CancellationToken ct)
    {
        var (tcp, ssl) = await LanTlsServer.ConnectPinnedClientAsync(host, bulkPort, expectedFingerprintHex, ct);
        await using var _ = ssl;
        using var __ = tcp;

        await LanTlsServer.AuthenticatePeerClientAsync(ssl, sessionKey, deviceId, deviceName, "windows", ct);

        string reqId = Guid.NewGuid().ToString("N");
        await Wire.WriteAsync(ssl, new(LogicalChannel.Control, 1, 0,
            Message.Create("bulk.push", WireJson.Object(
                ("transferId", transferId),
                ("itemIndex", itemIndex),
                ("isDirectory", isDirectory)), id: reqId).Encode()), ct);

        var replyFrame = await Wire.ReadAsync(ssl, ct);
        var reply = Message.Decode(replyFrame.Payload);
        if (reply.Type != "bulk.ready")
        {
            string err = reply.Body.TryGetProperty("error", out var e) ? e.GetString() ?? "Bulk push rejected" : "Bulk push rejected";
            throw new IOException(err);
        }

        return isDirectory
            ? await BulkStreamProtocol.WriteDirectoryStreamAsync(ssl, sourcePath, onProgress, ct)
            : await BulkStreamProtocol.WriteFileAsync(ssl, sourcePath, onProgress, ct);
    }
}
