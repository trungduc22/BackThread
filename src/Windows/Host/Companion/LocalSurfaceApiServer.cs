using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using BackThread.Transport;

namespace BackThread.Host.Companion;

/// <summary>
/// Loopback-only HTTP/1.1 API (<c>127.0.0.1:23456</c>) implemented directly over <see cref="TcpListener"/>
/// (zero <c>HttpListener</c> URLACL admin requirements, 100% Native AOT compatible).
/// Local plugins such as the BackThread Minecraft Fabric mod authenticate with the owner-only token
/// in <c>surface-token.txt</c> via <c>X-BackThread-Token</c>.
/// </summary>
public sealed class LocalSurfaceApiServer : IAsyncDisposable
{
    public const int DefaultPort = 23456;
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxBodyBytes = 512 * 1024;
    private const int MaxBufferedEvents = 256;

    private readonly string tokenPath;
    private readonly byte[] tokenUtf8;
    private readonly int preferredPort;
    private readonly Lock eventGate = new();
    private readonly List<(long Seq, CompanionSurfaceEvent Event)> eventRing = new(MaxBufferedEvents);
    private readonly List<TaskCompletionSource<bool>> waiters = [];
    private readonly CancellationTokenSource stopCts = new();

    private TcpListener? listener;
    private Task? acceptTask;
    private long eventSeq;

    public int Port { get; private set; }
    public string TokenPath => tokenPath;
    public Func<CompanionSurfaceDocument, CancellationToken, Task>? OnSurfacePushedAsync { get; set; }
    public event Action<string>? Log;

    public LocalSurfaceApiServer(string dataDirectory, int preferredPort = DefaultPort)
    {
        Directory.CreateDirectory(dataDirectory);
        this.tokenPath = Path.Combine(dataDirectory, "surface-token.txt");
        this.preferredPort = preferredPort;
        string token = LoadOrCreateToken(this.tokenPath);
        this.tokenUtf8 = Encoding.UTF8.GetBytes(token);
    }

    public string ReadTokenForOwner() => Encoding.UTF8.GetString(tokenUtf8);

    public void Start()
    {
        if (acceptTask is not null) return;
        int[] candidates = preferredPort > 0 ? [preferredPort, 0] : [0];
        foreach (int candidate in candidates)
        {
            var l = new TcpListener(IPAddress.Loopback, candidate);
            try
            {
                l.Start(16);
                listener = l;
                Port = ((IPEndPoint)l.LocalEndpoint).Port;
                break;
            }
            catch (SocketException)
            {
                try { l.Stop(); } catch { }
            }
        }
        if (listener is null)
        {
            Log?.Invoke("Local Companion Surface API could not bind 127.0.0.1.");
            return;
        }
        acceptTask = Task.Run(() => AcceptLoopAsync(stopCts.Token));
        Log?.Invoke($"Local Companion Surface API listening on http://127.0.0.1:{Port}/");
    }

    public void EnqueueEvent(CompanionSurfaceEvent ev)
    {
        List<TaskCompletionSource<bool>> wake;
        lock (eventGate)
        {
            eventSeq++;
            eventRing.Add((eventSeq, ev));
            if (eventRing.Count > MaxBufferedEvents)
                eventRing.RemoveAt(0);
            wake = waiters.ToList();
            waiters.Clear();
        }
        foreach (var tcs in wake)
            tcs.TrySetResult(true);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener is not null)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log?.Invoke("Surface API accept error: " + ex.Message);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        await using (var stream = client.GetStream())
        {
            stream.ReadTimeout = 10_000;
            stream.WriteTimeout = 10_000;

            var req = await ReadHttpRequestAsync(stream, ct).ConfigureAwait(false);
            if (req is null)
                return;

            var (method, target, headers, body) = req.Value;
            int qIdx = target.IndexOf('?');
            string path = qIdx >= 0 ? target[..qIdx] : target;
            string query = qIdx >= 0 ? target[(qIdx + 1)..] : "";

            if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) && path == "/v1/health")
            {
                await WriteJsonAsync(stream, 200, "OK", WireJson.String(new CompanionHealthResponse(true, "0.10.0")), ct).ConfigureAwait(false);
                return;
            }

            if (!headers.TryGetValue("x-backthread-token", out string? providedToken) ||
                !ConstantTimeTokenMatch(providedToken, tokenUtf8))
            {
                await WriteJsonAsync(stream, 401, "Unauthorized", """{"error":"Missing or invalid X-BackThread-Token"}""", ct).ConfigureAwait(false);
                return;
            }

            if (method.Equals("POST", StringComparison.OrdinalIgnoreCase) && path == "/v1/surface/push")
            {
                CompanionSurfaceDocument? doc = null;
                try
                {
                    doc = WireJson.Read<CompanionSurfaceDocument>(Encoding.UTF8.GetString(body));
                }
                catch { }

                if (doc is null || string.IsNullOrWhiteSpace(doc.ProfileId) || doc.Widgets is null)
                {
                    await WriteJsonAsync(stream, 400, "Bad Request", """{"error":"Invalid CompanionSurfaceDocument"}""", ct).ConfigureAwait(false);
                    return;
                }

                if (OnSurfacePushedAsync is not null)
                    await OnSurfacePushedAsync(doc, ct).ConfigureAwait(false);
                await WriteJsonAsync(stream, 200, "OK", """{"accepted":true}""", ct).ConfigureAwait(false);
                return;
            }

            if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) && path == "/v1/surface/events")
            {
                long since = ParseQueryLong(query, "since", 0);
                int waitMs = (int)Math.Clamp(ParseQueryLong(query, "waitMs", 0), 0, 25_000);
                var (latestSeq, items) = await WaitForEventsAsync(since, waitMs, ct).ConfigureAwait(false);
                string json = WireJson.String(new CompanionEventsResponse(latestSeq, items));
                await WriteJsonAsync(stream, 200, "OK", json, ct).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(stream, 404, "Not Found", """{"error":"Unknown endpoint"}""", ct).ConfigureAwait(false);
        }
    }

    private async Task<(long Seq, CompanionSurfaceEvent[] Events)> WaitForEventsAsync(long since, int waitMs, CancellationToken ct)
    {
        TaskCompletionSource<bool>? waiter = null;
        lock (eventGate)
        {
            var matched = eventRing.Where(x => x.Seq > since).Select(x => x.Event).ToArray();
            if (matched.Length > 0 || waitMs <= 0)
                return (eventSeq, matched);
            waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add(waiter);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(waitMs);
        try
        {
            await waiter.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (eventGate) waiters.Remove(waiter);
        }

        lock (eventGate)
        {
            var matched = eventRing.Where(x => x.Seq > since).Select(x => x.Event).ToArray();
            return (eventSeq, matched);
        }
    }

    private static async Task<(string Method, string Target, Dictionary<string, string> Headers, byte[] Body)?> ReadHttpRequestAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        byte[] headerBuf = new byte[MaxHeaderBytes];
        int totalRead = 0;
        int headerEnd = -1;

        while (totalRead < MaxHeaderBytes)
        {
            int n = await stream.ReadAsync(headerBuf.AsMemory(totalRead, MaxHeaderBytes - totalRead), ct).ConfigureAwait(false);
            if (n <= 0) return null;
            totalRead += n;
            headerEnd = IndexOfHeaderTerminator(headerBuf.AsSpan(0, totalRead));
            if (headerEnd >= 0) break;
        }
        if (headerEnd < 0) return null;

        string headerText = Encoding.ASCII.GetString(headerBuf, 0, headerEnd);
        string[] lines = headerText.Split(["\r\n", "\n"], StringSplitOptions.None);
        if (lines.Length == 0) return null;

        string[] reqParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (reqParts.Length < 2) return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            string k = lines[i][..colon].Trim().ToLowerInvariant();
            string v = lines[i][(colon + 1)..].Trim();
            headers[k] = v;
        }

        int contentLength = 0;
        if (headers.TryGetValue("content-length", out string? clStr) &&
            int.TryParse(clStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCl))
        {
            if (parsedCl < 0 || parsedCl > MaxBodyBytes) return null;
            contentLength = parsedCl;
        }

        byte[] body = new byte[contentLength];
        int bodyStart = headerEnd + 4;
        int alreadyInBuf = Math.Min(contentLength, Math.Max(0, totalRead - bodyStart));
        if (alreadyInBuf > 0)
            Buffer.BlockCopy(headerBuf, bodyStart, body, 0, alreadyInBuf);

        int offset = alreadyInBuf;
        while (offset < contentLength)
        {
            int n = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
            if (n <= 0) return null;
            offset += n;
        }

        return (reqParts[0], reqParts[1], headers, body);
    }

    private static int IndexOfHeaderTerminator(ReadOnlySpan<byte> buf)
    {
        for (int i = 0; i <= buf.Length - 4; i++)
        {
            if (buf[i] == (byte)'\r' && buf[i + 1] == (byte)'\n' && buf[i + 2] == (byte)'\r' && buf[i + 3] == (byte)'\n')
                return i;
        }
        return -1;
    }

    private static async Task WriteJsonAsync(NetworkStream stream, int code, string reason, string json, CancellationToken ct)
    {
        byte[] payload = Encoding.UTF8.GetBytes(json);
        string head = $"HTTP/1.1 {code} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
        byte[] headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static long ParseQueryLong(string query, string name, long fallback)
    {
        if (string.IsNullOrEmpty(query)) return fallback;
        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            if (!part[..eq].Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (long.TryParse(part[(eq + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long val))
                return val;
        }
        return fallback;
    }

    private static bool ConstantTimeTokenMatch(string? provided, byte[] expectedUtf8)
    {
        if (string.IsNullOrWhiteSpace(provided)) return false;
        byte[] actualUtf8 = Encoding.UTF8.GetBytes(provided.Trim());
        return actualUtf8.Length == expectedUtf8.Length &&
               CryptographicOperations.FixedTimeEquals(actualUtf8, expectedUtf8);
    }

    private static string LoadOrCreateToken(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                string existing = File.ReadAllText(path).Trim();
                if (existing.Length >= 32)
                    return existing;
            }
        }
        catch { }

        string fresh = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        try
        {
            File.WriteAllText(path, fresh);
            LanCertificateStore.RestrictToOwner(path);
        }
        catch { }
        return fresh;
    }

    public async ValueTask DisposeAsync()
    {
        stopCts.Cancel();
        try { listener?.Stop(); } catch { }
        if (acceptTask is not null)
        {
            try { await acceptTask; } catch { }
        }
        stopCts.Dispose();
    }
}
