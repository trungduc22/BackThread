using System.Diagnostics;
using System.Text.Json;
using BackThread.Desktop;
using LopitanCore.Abstractions;
using LopitanCore.Ipc;
using NativeShellKit.Abstractions.Identity;
using NativeShellKit.Security;

namespace BackThread.App.Services;

public sealed class DaemonException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Typed dashboard client for BackThread.Daemon. Requests are HMAC-signed by NativeShellKit and every
/// response envelope is verified too (mutual authentication). If the daemon is not running, the sibling
/// BackThread.Daemon.exe is started once and the handshake is retried.
/// </summary>
public sealed class DaemonClient
{
    private readonly AppIdentity identity;
    private readonly NamedPipeTaskExecutor client;
    private readonly SemaphoreSlim connectGate = new(1, 1);
    private bool handshakeDone;
    private long lastFailedConnectTickMs;

    public DaemonClient(AppIdentity identity)
    {
        this.identity = identity ?? throw new ArgumentNullException(nameof(identity));
        PipeName = ControlPipe.GetName(identity);
        client = new NamedPipeTaskExecutor("backthread.desktop", "BackThread daemon", PipeName,
            DaemonOperations.All, codec: new PooledFrameCodec(128 * 1024), connectTimeout: TimeSpan.FromMilliseconds(700),
            currentUserOnly: true, authenticator: ControlPipe.CreateAuthenticator(identity));
    }

    public bool IsConnected => handshakeDone;
    public string PipeName { get; }
    public string? LastError { get; private set; }

    public Task<JsonElement> CallAsync(string operation, CancellationToken ct = default) =>
        CallAsync(operation, default(EmptyRequest), ct);

    internal Task<JsonElement> CallAsync<T>(string operation, T request, CancellationToken ct = default) =>
        SendAsync(operation, AppIpcContract.Encode(operation, request), ct);

    internal async Task<TResponse> CallAsync<TRequest, TResponse>(
        string operation, TRequest request, CancellationToken ct = default)
    {
        var result = await CallAsync(operation, request, ct).ConfigureAwait(false);
        return AppIpcContract.Decode<TResponse>(operation, result);
    }

    private async Task<JsonElement> SendAsync(string operation, string json, CancellationToken ct)
    {
        await EnsureConnectedAsync(ct).ConfigureAwait(false);
        TaskStatusUpdate response = await client.ExecuteAsync(ControlPipe.Request(operation, json), null, ct).ConfigureAwait(false);
        if (response.State != TaskExecutionState.Completed)
        {
            string code = response.ErrorCode ?? "ERROR";
            LastError = response.Message ?? code;
            if (code == EcosystemErrorCodes.PeerUnavailable)
                handshakeDone = false;
            throw new DaemonException(code, LastError);
        }

        using var doc = JsonDocument.Parse(response.Output?.GetValueOrDefault("json") ?? "{}");
        LastError = null;
        return doc.RootElement.Clone();
    }
    public async Task EnsureConnectedAsync(CancellationToken ct = default)
    {
        if (handshakeDone)
            return;
        await connectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (handshakeDone)
                return;
            if (await TryHandshakeAsync(ct).ConfigureAwait(false))
                return;

            // Avoid repeatedly blocking callers in a 10s retry loop when daemon is unavailable.
            long now = Environment.TickCount64;
            if (lastFailedConnectTickMs != 0 && (now - lastFailedConnectTickMs) < 8_000)
                throw new DaemonException("UNREACHABLE", "BackThread daemon is offline: " + (LastError ?? "not running"));

            if (!TryLaunchDaemon())
            {
                lastFailedConnectTickMs = Environment.TickCount64;
                throw new DaemonException("DAEMON_NOT_FOUND",
                    $"BackThread.Daemon.exe was not found next to the settings app (set {DaemonContract.DaemonPathEnvironmentVariable}).");
            }

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(350, ct).ConfigureAwait(false);
                if (await TryHandshakeAsync(ct).ConfigureAwait(false))
                {
                    lastFailedConnectTickMs = 0;
                    return;
                }
            }
            lastFailedConnectTickMs = Environment.TickCount64;
            throw new DaemonException("UNREACHABLE", "BackThread daemon did not answer the IPC handshake: " + LastError);
        }
        finally
        {
            connectGate.Release();
        }
    }

    private async Task<bool> TryHandshakeAsync(CancellationToken ct)
    {
        try
        {
            var health = await client.CheckHealthAsync(ct).ConfigureAwait(false);
            if (health is null || !health.IsHealthy || health.ProtocolVersion != EcosystemWireProtocol.CurrentProtocolVersion ||
                !string.Equals(health.PeerId, identity.AppId, StringComparison.OrdinalIgnoreCase))
            {
                LastError = client.LastErrorMessage ?? "The daemon did not present the expected authenticated identity.";
                return false;
            }
            handshakeDone = true;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastError = ex.Message;
            return false;
        }
    }

    private static bool TryLaunchDaemon()
    {
        string? exe = DaemonContract.ResolveSibling(DaemonContract.DaemonExecutableName, DaemonContract.DaemonPathEnvironmentVariable);
        if (exe is null)
            return false;
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe)!
            });
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Null-safe readers for the daemon's camelCase JSON payloads.</summary>
public static class Json
{
    public static JsonElement? Get(this JsonElement element, string path)
    {
        var current = element;
        foreach (string part in path.Split('.'))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out var next))
                return null;
            current = next;
        }
        return current.ValueKind == JsonValueKind.Null ? null : current;
    }

    public static string Str(this JsonElement element, string path, string fallback = "—")
    {
        var value = element.Get(path);
        if (value is null)
            return fallback;
        return value.Value.ValueKind switch
        {
            JsonValueKind.String => value.Value.GetString() ?? fallback,
            JsonValueKind.True => "Yes",
            JsonValueKind.False => "No",
            JsonValueKind.Number => value.Value.TryGetInt64(out long l) ? l.ToString() : value.Value.GetDouble().ToString("0.#"),
            _ => value.Value.GetRawText()
        };
    }

    public static double? Num(this JsonElement element, string path)
    {
        var value = element.Get(path);
        return value is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : null;
    }

    public static bool Bool(this JsonElement element, string path) =>
        element.Get(path) is { ValueKind: JsonValueKind.True };

    public static IEnumerable<JsonElement> Items(this JsonElement element, string path) =>
        element.Get(path) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray().ToArray() : [];
}
