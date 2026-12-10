using System.Collections.Concurrent;
using BackThread.Audio;
using BackThread.Transport;
using BackThread.Worker;
using LopitanCore.Abstractions;
using LopitanCore.Engine;

namespace BackThread.Host;

public sealed record PeerSnapshot(string PeerId, string DeviceId, string PcId, TransportRouteKind Route,
    long Generation, float Gain, bool Muted, int PacketMs, bool Selected, bool MixerSupported);
public sealed record PeerLeaseStatus(PeerSnapshot Peer, string[] Capabilities, int TtlSeconds);
public sealed record PeerAudioMetadata(string PeerId, string PcId, long Generation, float Gain, bool Muted);
public sealed record PeerAudioStart(int SampleRate, int Channels, int Bits, int PacketMs, int PrimeMs,
    int RingCapacityMs, string PeerId, string PcId, long Generation, float Gain, bool Muted);
public sealed record PeerTarget(string PeerId, long Generation);
public sealed record PeerGainRequest(string PeerId, long Generation, float Gain);
public sealed record PeerMuteRequest(string PeerId, long Generation, bool? Muted);

internal sealed class PeerSession : IDisposable
{
    private int reportedPeerCount = 1;
    private int mixerSupported;
    private int meshPeerSupported;
    private int kvmSupported;
    private int fileDragSupported;
    private int audioReceiverSupported;
    private int surroundSupported;
    private int clipboardSupported;
    private int companionSupported;
    private int portalSupported;
    private string deviceKind = "ios";
    public required string Id { get; init; }
    public required string DeviceId { get; init; }
    public required string PcId { get; init; }
    public required TransportRouteKind Route { get; init; }
    public required string RemoteAddress { get; init; }
    public required Connection Connection { get; init; }
    public required RemoteWorker Worker { get; init; }
    public required long Generation { get; init; }
    public required CancellationTokenSource Lifetime { get; init; }
    public required CancellationToken Token { get; init; }
    public required SessionLease[] Leases { get; init; }
    public SemaphoreSlim AudioChanged { get; } = new(0, 1);
    public SemaphoreSlim MixerWrites { get; } = new(1, 1);
    public LoopbackBridge Bridge { get; } = new();
    public PeerAudioMetadata Mixer { get => Volatile.Read(ref mixer); set => Volatile.Write(ref mixer, value); }
    private PeerAudioMetadata mixer = null!;
    public volatile ClientViewportState Viewport = new();
    public bool SupportsMixer => Volatile.Read(ref mixerSupported) != 0;
    public bool SupportsMeshPeer => Volatile.Read(ref meshPeerSupported) != 0;
    public bool SupportsKvm => Volatile.Read(ref kvmSupported) != 0;
    public bool SupportsFileDrag => Volatile.Read(ref fileDragSupported) != 0;
    public bool SupportsAudioReceiver => Volatile.Read(ref audioReceiverSupported) != 0;
    public bool SupportsSurround => Volatile.Read(ref surroundSupported) != 0;
    public bool SupportsClipboard => Volatile.Read(ref clipboardSupported) != 0;
    public bool SupportsCompanion => Volatile.Read(ref companionSupported) != 0;
    public bool SupportsPortal => Volatile.Read(ref portalSupported) != 0;
    public string DeviceKind => Volatile.Read(ref deviceKind);
    public int ReportedPeerCount => Volatile.Read(ref reportedPeerCount);
    public volatile bool Ready;


    public void SetCapabilities(System.Text.Json.JsonElement hello)
    {
        if (hello.ValueKind != System.Text.Json.JsonValueKind.Object)
            return;
        if (hello.TryGetProperty("deviceKind", out var dk) && dk.ValueKind == System.Text.Json.JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(dk.GetString()))
            Volatile.Write(ref deviceKind, dk.GetString()!.Trim().ToLowerInvariant());
        if (!hello.TryGetProperty("capabilities", out var caps) || caps.ValueKind != System.Text.Json.JsonValueKind.Array)
            return;
        var names = caps.EnumerateArray().Where(x => x.ValueKind == System.Text.Json.JsonValueKind.String)
            .Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal);
        Volatile.Write(ref mixerSupported, names.Contains("multi-pc-v1") && names.Contains("peer-mixer-v1") ? 1 : 0);
        Volatile.Write(ref meshPeerSupported, names.Contains("mesh-peer-v1") ? 1 : 0);
        Volatile.Write(ref kvmSupported, names.Contains("kvm-v1") ? 1 : 0);
        Volatile.Write(ref fileDragSupported, names.Contains("file-drag-v1") ? 1 : 0);
        Volatile.Write(ref audioReceiverSupported, names.Contains("pcm") || names.Contains("audio-receiver-v1") ? 1 : 0);
        Volatile.Write(ref surroundSupported, names.Contains("surround-v1") ? 1 : 0);
        Volatile.Write(ref clipboardSupported, names.Contains("clipboard-v1") ? 1 : 0);
        Volatile.Write(ref companionSupported, names.Contains("companion-v1") ? 1 : 0);
        Volatile.Write(ref portalSupported, names.Contains("portal-v1") ? 1 : 0);
    }

    public void SetPeerCount(int count) => Volatile.Write(ref reportedPeerCount, Math.Clamp(count, 1, 8));

    public void WakeAudio()
    {
        try { AudioChanged.Release(); } catch (SemaphoreFullException) { } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        AudioChanged.Dispose();
    }
}

internal sealed class PeerSessions(int capacity, TimeSpan ttl, TimeProvider? clock = null) : IAsyncDisposable
{
    internal const string Audio = "audio";
    internal const string Media = "media";
    internal const string Offload = "offload";
    private readonly ConcurrentDictionary<string, PeerSession> sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock gate = new();
    private readonly GenerationFence fence = new();
    private readonly ResourceOwner[] owners = [new(Audio, capacity, 0, ttl, clock),
        new(Media, capacity, 0, ttl, clock), new(Offload, capacity, 0, ttl, clock)];
    private PeerSession? selected;

    public PeerSession? Selected => Volatile.Read(ref selected);
    public int Count => sessions.Count;

    public PeerSession? Admit(string deviceId, string pcId, TransportRouteKind route,
        string remote, Connection connection, CancellationTokenSource lifetime)
    {
        lock (gate)
        {
            if (sessions.Count >= capacity || sessions.Values.Any(peer =>
                    string.Equals(peer.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase) && peer.Route == route))
                return null;

            // Preserve the original device ID for the first link. A second route to that device gets a separate ID.
            var id = sessions.ContainsKey(deviceId) ? deviceId + "@" + route : deviceId;
            if (sessions.ContainsKey(id))
                return null;
            long generation = fence.NextGeneration();
            var leases = new SessionLease[owners.Length];
            for (int i = 0; i < owners.Length; i++)
            {
                var scope = Scope(owners[i].ResourceId, id);
                var admission = owners[i].Admit(scope);
                if (admission.State != AdmissionState.Granted)
                {
                    for (int j = 0; j < i; j++)
                        owners[j].Leases.Revoke(leases[j].Id, id);
                    return null;
                }
                leases[i] = admission.WhenGranted!.GetAwaiter().GetResult();
                fence.TryAccept(scope, generation);
            }

            var peer = new PeerSession { Id = id, DeviceId = deviceId, PcId = pcId, Route = route,
                RemoteAddress = remote, Connection = connection, Worker = new(connection), Generation = generation,
                Lifetime = lifetime, Token = lifetime.Token, Leases = leases, Mixer = new(id, pcId, generation, 1, false) };
            sessions[id] = peer;
            return peer;
        }
    }

    public void MarkReady(PeerSession peer)
    {
        lock (gate)
        {
            peer.Ready = true;
            if (selected is null)
                PickFallback();
        }
    }

    public void Remove(PeerSession peer)
    {
        lock (gate)
        {
            if (!sessions.TryRemove(new KeyValuePair<string, PeerSession>(peer.Id, peer)))
                return;
            for (int i = 0; i < owners.Length; i++)
                owners[i].Leases.Revoke(peer.Leases[i].Id, peer.Id);
            peer.Ready = false;
            if (ReferenceEquals(selected, peer))
                PickFallback();
        }
    }

    public void CancelDevice(string deviceId)
    {
        foreach (var peer in sessions.Values)
        {
            if (string.Equals(peer.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                try { peer.Lifetime.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public PeerSession[] ReadyPeers()
    {
        lock (gate)
            return sessions.Values.Where(peer => peer.Ready && !peer.Token.IsCancellationRequested)
                .OrderBy(peer => peer.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public bool Renew(PeerSession peer)
    {
        for (int i = 0; i < owners.Length; i++)
            if (!owners[i].Leases.Heartbeat(peer.Leases[i].Id, peer.Id))
                return false;
        return true;
    }

    public bool IsCurrent(PeerSession peer, string capability) =>
        !peer.Token.IsCancellationRequested && sessions.TryGetValue(peer.Id, out var current) &&
        ReferenceEquals(current, peer) && fence.GetLatestGeneration(Scope(capability, peer.Id)) == peer.Generation &&
        peer.Leases.Any(lease => lease.Scope.ResourceId == capability && !lease.Revoked.IsCancellationRequested);

    public PeerSession Require(PeerTarget target, string capability)
    {
        if (string.IsNullOrWhiteSpace(target.PeerId) || target.PeerId.Length > 160 || target.Generation <= 0)
            throw new InvalidDataException("A valid peerId and generation are required.");
        if (!sessions.TryGetValue(target.PeerId, out var peer) || !peer.Ready ||
            peer.Generation != target.Generation || !IsCurrent(peer, capability))
            throw new InvalidDataException("Peer is unavailable or the generation is stale.");
        return peer;
    }

    public PeerSession Select(PeerTarget target)
    {
        lock (gate)
        {
            var peer = Require(target, Media);
            Volatile.Write(ref selected, peer);
            return peer;
        }
    }

    public int PacketMs(PeerSession peer) =>
        peer.SupportsMixer && peer.Route != TransportRouteKind.Usb &&
        Math.Max(ReadyPeers().Length, peer.ReportedPeerCount) >= 2 ? 20 : 10;

    public PeerSnapshot Snapshot(PeerSession peer)
    {
        var mixer = peer.Mixer;
        return new(peer.Id, peer.DeviceId, peer.PcId, peer.Route, peer.Generation,
            mixer.Gain, mixer.Muted, PacketMs(peer), ReferenceEquals(Selected, peer), peer.SupportsMixer);
    }

    public PeerLeaseStatus LeaseStatus(PeerTarget target)
    {
        var peer = Require(target, Media);
        return new(Snapshot(peer), owners.Select(owner => owner.ResourceId)
            .Where(capability => IsCurrent(peer, capability)).ToArray(), (int)ttl.TotalSeconds);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var owner in owners)
            await owner.DisposeAsync();
    }

    private void PickFallback() => Volatile.Write(ref selected, sessions.Values
        .Where(peer => peer.Ready && !peer.Token.IsCancellationRequested)
        .OrderBy(peer => peer.SupportsMeshPeer && !peer.SupportsMixer && peer.DeviceKind is "windows" or "macos" ? 1 : 0)
        .ThenBy(peer => peer.Route == TransportRouteKind.Usb ? 0 : 1)
        .ThenBy(peer => peer.Id, StringComparer.OrdinalIgnoreCase).FirstOrDefault());

    private static CoordinationScope Scope(string capability, string id) => new(capability, id, capability);
}
