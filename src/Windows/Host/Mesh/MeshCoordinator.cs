using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using BackThread.Audio;
using BackThread.Transport;

namespace BackThread.Host.Mesh;

/// <summary>
/// Coordinates Stage 1 Flexible Mesh Hub (Master &lt;-&gt; Peer role toggle, up to 8 peers),
/// 2D Spatial KVM routing over <see cref="LogicalChannel.Input"/>, and QoS-isolated Cross-OS Seamless File Drag
/// over <see cref="BulkTlsServer"/> / <see cref="BulkTlsClient"/>.
/// </summary>
public sealed class MeshCoordinator : IAsyncDisposable
{
    private sealed class ConnectedMeshPeer
    {
        public required string NodeId { get; init; }
        public required string Name { get; set; }
        public required string DeviceKind { get; set; }
        public required string Role { get; set; }
        public required Connection Connection { get; init; }
        public required string RemoteAddress { get; init; }
        public int BulkPort { get; set; }
        public string? Fingerprint { get; set; }
        public byte[] SessionKey { get; set; } = [];
        public bool SupportsKvm { get; set; }
        public bool SupportsFileDrag { get; set; }
        public ScreenMetricsSnapshot Screen { get; set; } = new(1920, 1080);
    }

    private sealed class IncomingTransferState
    {
        public required BulkDragOfferManifest Offer { get; init; }
        public required ConnectedMeshPeer SourcePeer { get; init; }
        public required string StagingDir { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public bool PushMode { get; init; }
        public bool AutoSave { get; init; }
        public int CompletedPushCount;
        public ConcurrentDictionary<int, TaskCompletionSource<string>> PushWaiters { get; } = new();
        public ConcurrentDictionary<int, Task<string>> MaterializedItems { get; } = new();
    }

    private readonly string dataDirectory;
    private readonly string configPath;
    private readonly string mastersPath;
    private readonly string stagingRoot;
    private readonly byte[] localSessionKey;
    private readonly int maxPeerSessions;
    private readonly bool enableOsHooks;
    private readonly Lock stateGate = new();
    private readonly ConcurrentDictionary<string, ConnectedMeshPeer> meshPeers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MeshActiveTransferSnapshot> transfers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IncomingTransferState> incomingOffers = new(StringComparer.OrdinalIgnoreCase);

    private MeshKvmConfig config;
    private List<MeshMasterProfile> savedMasters;
    private string localNodeId;
    private string localName;
    private string? localFingerprint;
    private BulkTlsServer? bulkServer;
    private MdnsBrowser? mdnsBrowser;
    private WindowsKvmBackend? kvmBackend;
    private WindowsFileDragBackend? fileDragBackend;
    private WindowsClipboardWatcher? clipboardWatcher;
    private WasapiPcmRenderer? peerAudioRenderer;
    private CancellationTokenSource? peerSourceCaptureCts;
    private Task? peerSourceCaptureTask;
    private Timer? kvmHeartbeatTimer;

    private CancellationTokenSource? peerClientCts;
    private Task? peerClientTask;
    private string peerClientState = "idle";
    private string? peerClientError;
    private string? connectedMasterPcId;
    private string? connectedMasterName;

    private string? activeKvmTargetNodeId;
    private long lastLocalEdgeDragTickMs = -10_000;
    private string? pendingIncomingDragOfferId;
    private bool disposed;

    public MeshLayoutEngine Layout { get; } = new();
    public ClipboardSyncCoordinator Clipboard { get; }
    public int BulkPort => bulkServer?.Port ?? 0;
    public MeshRole CurrentRole => ParseRole(config.Role);
    public string LocalNodeId => localNodeId;
    public string? AutoSaveDropDirectoryOverride { get; set; }
    public event Action<string>? Log;

    public MeshCoordinator(
        string dataDirectory,
        byte[] localSessionKey,
        int maxPeerSessions,
        string? localNodeId = null,
        string? localName = null,
        bool enableOsHooks = true)
    {
        this.dataDirectory = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(this.dataDirectory);
        this.configPath = Path.Combine(this.dataDirectory, "mesh-kvm.json");
        this.mastersPath = Path.Combine(this.dataDirectory, "mesh-masters.json");
        this.stagingRoot = Path.Combine(this.dataDirectory, "filedrag-staging");
        this.localSessionKey = localSessionKey;
        this.maxPeerSessions = Math.Clamp(maxPeerSessions, 1, 8);
        this.enableOsHooks = enableOsHooks && OperatingSystem.IsWindows();
        this.localName = string.IsNullOrWhiteSpace(localName) ? Environment.MachineName : localName.Trim();
        this.localNodeId = string.IsNullOrWhiteSpace(localNodeId)
            ? "win-" + this.localName.ToLowerInvariant()
            : localNodeId;

        config = LoadConfig(configPath);
        savedMasters = LoadMasters(mastersPath);
        if (config.SavedLayout is { Length: > 0 })
            Layout.LoadSavedLayout(config.SavedLayout, this.localNodeId);

        Clipboard = new ClipboardSyncCoordinator(this.dataDirectory, this.localNodeId, this.localName);
        Clipboard.Log += msg => Log?.Invoke(msg);
        Clipboard.BroadcastMessageAsync = BroadcastClipboardMessageAsync;
        Clipboard.RegisterBulkImageOffer = RegisterClipboardBulkOffer;
        Clipboard.PullRemoteImageAsync = PullRemoteClipboardImageAsync;

        var metrics = OperatingSystem.IsWindows()
            ? WindowsKvmBackend.ReadLocalScreenMetrics()
            : new ScreenMetricsSnapshot(1920, 1080);

        Layout.UpsertNode(new MeshNodeLayout(
            NodeId: this.localNodeId,
            Name: this.localName,
            DeviceKind: "windows",
            Role: config.Role,
            Width: metrics.Width,
            Height: metrics.Height,
            Scale: metrics.Scale,
            LayoutX: 0,
            LayoutY: 0,
            Online: true,
            IsLocal: true,
            SupportsKvm: config.KvmEnabled,
            SupportsFileDrag: config.FileDragEnabled,
            BulkPort: 0,
            Monitors: metrics.Monitors), preserveSavedPosition: true);
    }

    public void Start(X509Certificate2? serverCertificate, int controlPort, int? avoidBulkPort, IPAddress? bindAddress = null)
    {
        if (disposed) return;

        if (serverCertificate is not null)
        {
            string previousLocalId = localNodeId;
            localFingerprint = LanCertificateStore.GetFingerprint(serverCertificate);
            localNodeId = LanCertificateStore.GetPcId(localFingerprint);
            Layout.RenameNode(previousLocalId, localNodeId);
            try
            {
                int preferredBulk = controlPort > 0 ? controlPort + 1 : 0;
                bulkServer = new BulkTlsServer(serverCertificate, localSessionKey, preferredBulk, bindAddress, avoidBulkPort)
                {
                    SessionKeyResolver = ResolveBulkSessionKey,
                    OnIncomingPushAsync = HandleIncomingBulkPushAsync
                };
                bulkServer.Log += msg => Log?.Invoke(msg);
                bulkServer.Start();
            }
            catch (Exception ex)
            {
                Log?.Invoke("Bulk TLS server unavailable: " + ex.Message);
            }
        }

        PruneStaleStagingDirs(stagingRoot, TimeSpan.FromMinutes(30));
        RefreshLocalLayoutNode();

        if (enableOsHooks)
        {
            StartOsBackends();
            peerAudioRenderer = new WasapiPcmRenderer();
            mdnsBrowser = new MdnsBrowser();
            mdnsBrowser.Start();
        }

        if (CurrentRole == MeshRole.Peer)
            StartPeerClientLoop();
    }

    public ScreenMetricsSnapshot GetLocalScreenMetrics()
        => OperatingSystem.IsWindows()
            ? WindowsKvmBackend.ReadLocalScreenMetrics()
            : new ScreenMetricsSnapshot(1920, 1080);

    public MeshStatusSnapshot GetStatusSnapshot()
    {
        if (enableOsHooks)
            RefreshLocalLayoutNode(broadcastIfChanged: true);

        lock (stateGate)
        {
            var masters = savedMasters.Select(m => new MeshMasterSummary(
                m.PcId,
                m.PcName,
                LanCertificateStore.GetHumanCheckCode(m.Fingerprint),
                m.Port,
                m.Hosts,
                string.Equals(m.PcId, config.ActiveMasterPcId, StringComparison.OrdinalIgnoreCase))).ToArray();

            return new MeshStatusSnapshot(
                Role: config.Role,
                LocalNodeId: localNodeId,
                LocalName: localName,
                LocalDeviceKind: "windows",
                BulkPort: BulkPort,
                MaxPeerSessions: maxPeerSessions,
                KvmEnabled: config.KvmEnabled,
                FileDragEnabled: config.FileDragEnabled,
                EdgeDwellMs: config.EdgeDwellMs,
                CornerDeadZonePx: config.CornerDeadZonePx,
                SwapCtrlCmdForMac: config.SwapCtrlCmdForMac,
                ActiveKvmTargetNodeId: activeKvmTargetNodeId,
                IsBeingControlledRemotely: OperatingSystem.IsWindows() && (kvmBackend?.IsBeingControlledRemotely ?? false),
                ConnectedMasterPcId: connectedMasterPcId,
                ConnectedMasterName: connectedMasterName,
                PeerClientState: peerClientState,
                PeerClientError: peerClientError,
                Nodes: Layout.Snapshot(),
                DiscoveredMasters: mdnsBrowser?.Snapshot() ?? [],
                SavedMasters: masters,
                Transfers: transfers.Values.TakeLast(16).ToArray(),
                AllowCornerCrossing: config.AllowCornerCrossing,
                RightClickAction: config.RightClickAction,
                ScrollSensitivity: config.ScrollSensitivity,
                QuickJumpHotkeyEnabled: config.QuickJumpHotkeyEnabled);
        }
    }

    public MeshStatusSnapshot SetRole(MeshRoleSetRequest request)
    {
        var role = ParseRole(request.Role);
        lock (stateGate)
        {
            config.Role = role.ToString();
            if (!string.IsNullOrWhiteSpace(request.MasterPcId))
                config.ActiveMasterPcId = request.MasterPcId.Trim();
            SaveConfig();
        }

        PruneStaleStagingDirs(stagingRoot, TimeSpan.FromMinutes(30));
        RefreshLocalLayoutNode();
        if (role == MeshRole.Peer)
        {
            StartPeerClientLoop();
        }
        else
        {
            StopPeerClientLoop();
            lock (stateGate)
            {
                peerClientState = "idle";
                peerClientError = null;
                connectedMasterPcId = null;
                connectedMasterName = null;
            }
        }
        Log?.Invoke($"Mesh role switched to {role}");
        return GetStatusSnapshot();
    }

    public MeshStatusSnapshot UpdateKvmSettings(MeshKvmSettingsRequest req)
    {
        lock (stateGate)
        {
            if (req.KvmEnabled is bool kvm) config.KvmEnabled = kvm;
            if (req.FileDragEnabled is bool fd) config.FileDragEnabled = fd;
            if (req.EdgeDwellMs is int dwell) config.EdgeDwellMs = Math.Clamp(dwell, 0, 1000);
            if (req.AllowCornerCrossing is bool allow)
            {
                config.AllowCornerCrossing = allow;
                config.CornerDeadZonePx = allow ? 0 : 24;
            }
            if (req.CornerDeadZonePx is int dz) config.CornerDeadZonePx = Math.Clamp(dz, 0, 200);
            if (req.SwapCtrlCmdForMac is bool swap) config.SwapCtrlCmdForMac = swap;
            if (!string.IsNullOrWhiteSpace(req.RightClickAction))
            {
                string norm = req.RightClickAction.Trim().ToLowerInvariant();
                config.RightClickAction = norm is "home" or "long_press" ? norm : "back_swipe";
            }
            if (req.ScrollSensitivity is double ss && double.IsFinite(ss))
                config.ScrollSensitivity = Math.Clamp(ss, 0.5, 3.0);
            if (req.QuickJumpHotkeyEnabled is bool qj)
                config.QuickJumpHotkeyEnabled = qj;
            SaveConfig();
        }

        PruneStaleStagingDirs(stagingRoot, TimeSpan.FromMinutes(30));
        RefreshLocalLayoutNode();
        if (enableOsHooks && OperatingSystem.IsWindows())
        {
            kvmBackend?.UpdateSettings(
                config.EdgeDwellMs,
                config.CornerDeadZonePx,
                config.AllowCornerCrossing,
                config.ScrollSensitivity,
                config.QuickJumpHotkeyEnabled);
            if (!config.KvmEnabled) ReleaseKvmControl();
            SyncEdgeDragWindows();
        }
        _ = BroadcastLayoutSyncAsync(CancellationToken.None);
        return GetStatusSnapshot();
    }

    public void ToggleQuickJumpToFirstRemotePeer()
    {
        if (!config.KvmEnabled)
            return;
        string? activeTarget;
        lock (stateGate) activeTarget = activeKvmTargetNodeId;
        if (activeTarget is not null)
        {
            ReleaseKvmControl();
            return;
        }
        var peer = meshPeers.Values.FirstOrDefault(p => p.SupportsKvm);
        if (peer is null)
            return;
        var peerNode = Layout.GetNode(peer.NodeId);
        int targetY = Math.Max(28, (peerNode?.Height ?? 667) / 2);
        OnLocalEdgeCrossed(new EdgeCrossingDecision(
            localNodeId,
            peer.NodeId,
            ScreenEdge.Right,
            ScreenEdge.Left,
            32768,
            28,
            targetY));
    }

    public async Task<MeshStatusSnapshot> UpdateLayoutAsync(MeshLayoutUpdateRequest request, CancellationToken ct)
    {
        Layout.ApplyPositions(request.Nodes);
        lock (stateGate)
        {
            config.SavedLayout = Layout.Snapshot();
            SaveConfig();
        }
        SyncEdgeDragWindows();
        await BroadcastLayoutSyncAsync(ct);
        return GetStatusSnapshot();
    }

    public async Task<MeshStatusSnapshot> PairWithMasterAsync(string pairingUri, CancellationToken ct)
    {
        if (!QrPairingService.TryParsePairingUri(pairingUri, out var parsed) || parsed is null)
            throw new InvalidDataException("Invalid BackThread pairing URI (expected backthread://pair#v=1&...).");

        Exception? lastErr = null;
        MeshMasterClaimResult? claimed = null;
        foreach (string host in parsed.Hosts)
        {
            try
            {
                claimed = await LanTlsServer.ClaimPairingAsync(
                    host, parsed.Port, parsed.Fingerprint, parsed.OneTimeCode,
                    localNodeId, localName, "windows", ct);
                break;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastErr = ex;
            }
        }

        if (claimed is null)
            throw new IOException("Unable to claim pairing from Master: " + (lastErr?.Message ?? "no reachable host"), lastErr);

        var profile = new MeshMasterProfile(
            claimed.PcId, claimed.PcName, claimed.Fingerprint, claimed.SessionKeyHex,
            claimed.Port, claimed.Hosts, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        lock (stateGate)
        {
            savedMasters.RemoveAll(m => string.Equals(m.PcId, profile.PcId, StringComparison.OrdinalIgnoreCase));
            savedMasters.Add(profile);
            config.ActiveMasterPcId = profile.PcId;
            config.Role = nameof(MeshRole.Peer);
            SaveMasters();
            SaveConfig();
        }

        PruneStaleStagingDirs(stagingRoot, TimeSpan.FromMinutes(30));
        RefreshLocalLayoutNode();
        StartPeerClientLoop();
        Log?.Invoke($"Paired with Mesh Master '{profile.PcName}' ({profile.PcId}) over pinned TLS");
        return GetStatusSnapshot();
    }

    public void ReleaseKvmControl()
    {
        string? prevTarget;
        lock (stateGate)
        {
            prevTarget = activeKvmTargetNodeId;
            activeKvmTargetNodeId = null;
        }

        kvmHeartbeatTimer?.Dispose();
        kvmHeartbeatTimer = null;

        if (OperatingSystem.IsWindows())
        {
            kvmBackend?.ExitRemoteCapture(warpPoint: null);
            kvmBackend?.ForceReleaseAllInjected();
        }

        if (prevTarget is not null && meshPeers.TryGetValue(prevTarget, out var peer))
        {
            byte[] payload = InputWire.Encode(new InputEvent(InputEventKind.ReleaseAll, 0, 0, InputModifiers.None, 0, 0, MonotonicUs()));
            _ = SendInputFrameBestEffortAsync(peer.Connection, payload);
        }
    }

    public void CancelTransfer(string transferId, bool broadcast = true)
    {
        bulkServer?.CancelOffer(transferId);
        lock (stateGate)
        {
            if (string.Equals(pendingIncomingDragOfferId, transferId, StringComparison.OrdinalIgnoreCase))
                pendingIncomingDragOfferId = null;
        }
        if (incomingOffers.TryRemove(transferId, out var inc))
        {
            foreach (var waiter in inc.PushWaiters.Values)
                waiter.TrySetCanceled(inc.Cts.Token);
            try { inc.Cts.Cancel(); } catch { }
            try { inc.Cts.Dispose(); } catch { }
        }
        if (transfers.TryGetValue(transferId, out var snap))
            transfers[transferId] = snap with { State = "cancelled" };

        if (!broadcast)
            return;

        foreach (var peer in meshPeers.Values)
        {
            _ = SendControlBestEffortAsync(peer.Connection, "filedrag.cancel", WireJson.Object(("transferId", transferId)));
        }
    }

    private byte[]? ResolveBulkSessionKey(string? remoteDeviceId)
    {
        if (!string.IsNullOrWhiteSpace(remoteDeviceId))
        {
            if (meshPeers.TryGetValue(remoteDeviceId, out var peer) && peer.SessionKey.Length == 32)
                return peer.SessionKey;

            lock (stateGate)
            {
                var master = savedMasters.FirstOrDefault(m => string.Equals(m.PcId, remoteDeviceId, StringComparison.OrdinalIgnoreCase));
                if (master is not null)
                {
                    try
                    {
                        byte[] key = Convert.FromHexString(master.SessionKeyHex);
                        if (key.Length == 32) return key;
                    }
                    catch { }
                }
            }
        }
        return localSessionKey;
    }

    // ==================== Peer Registration (Master & Peer Client) ====================

    public void RegisterPeerFromHello(
        string nodeId,
        string name,
        string remoteAddress,
        Connection connection,
        JsonElement helloOrOkBody,
        byte[]? sessionKeyOverride = null,
        string? peerFingerprint = null,
        bool broadcastLayout = true)
    {
        var caps = new HashSet<string>(StringComparer.Ordinal);
        if (helloOrOkBody.TryGetProperty("capabilities", out var capsEl) && capsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in capsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                    caps.Add(s);
            }
        }

        bool isMesh = caps.Contains("mesh-peer-v1") || caps.Contains("kvm-v1") || caps.Contains("file-drag-v1");
        if (!isMesh) return;

        string deviceKind = helloOrOkBody.TryGetProperty("deviceKind", out var dk) && !string.IsNullOrWhiteSpace(dk.GetString())
            ? dk.GetString()!.Trim().ToLowerInvariant()
            : "unknown";
        string peerRole = helloOrOkBody.TryGetProperty("role", out var rl) && !string.IsNullOrWhiteSpace(rl.GetString())
            ? rl.GetString()!.Trim()
            : "Peer";
        int peerBulkPort = helloOrOkBody.TryGetProperty("bulkPort", out var bp) && bp.TryGetInt32(out int portVal) ? portVal : 0;
        string? fp = peerFingerprint ?? (helloOrOkBody.TryGetProperty("fingerprint", out var fpEl) ? fpEl.GetString() : null);

        var screen = ParseScreenMetrics(helloOrOkBody);
        var peer = new ConnectedMeshPeer
        {
            NodeId = nodeId,
            Name = name,
            DeviceKind = deviceKind,
            Role = peerRole,
            Connection = connection,
            RemoteAddress = remoteAddress,
            BulkPort = peerBulkPort,
            Fingerprint = fp,
            SessionKey = sessionKeyOverride ?? localSessionKey,
            SupportsKvm = caps.Contains("kvm-v1"),
            SupportsFileDrag = caps.Contains("file-drag-v1"),
            Screen = screen
        };
        meshPeers[nodeId] = peer;

        Layout.UpsertNode(new MeshNodeLayout(
            NodeId: nodeId,
            Name: name,
            DeviceKind: deviceKind,
            Role: peerRole,
            Width: screen.Width,
            Height: screen.Height,
            Scale: screen.Scale,
            LayoutX: 0,
            LayoutY: 0,
            Online: true,
            IsLocal: false,
            SupportsKvm: peer.SupportsKvm,
            SupportsFileDrag: peer.SupportsFileDrag,
            BulkPort: peerBulkPort,
            HostAddress: remoteAddress,
            Fingerprint: fp), preserveSavedPosition: true);

        SyncEdgeDragWindows();
        Log?.Invoke($"Mesh node online: '{name}' ({deviceKind}, kvm={peer.SupportsKvm}, fileDrag={peer.SupportsFileDrag}, bulkPort={peerBulkPort})");
        if (broadcastLayout)
            _ = BroadcastLayoutSyncAsync(CancellationToken.None);
    }

    public void UnregisterPeer(string nodeId)
    {
        if (meshPeers.TryRemove(nodeId, out _))
        {
            Layout.MarkOffline(nodeId);
            bool wasControlling;
            lock (stateGate)
            {
                wasControlling = string.Equals(activeKvmTargetNodeId, nodeId, StringComparison.OrdinalIgnoreCase);
            }
            if (wasControlling) ReleaseKvmControl();
            if (OperatingSystem.IsWindows())
                kvmBackend?.ForceReleaseAllInjected();
            SyncEdgeDragWindows();
            Log?.Invoke($"Mesh node offline: {nodeId}");
        }
    }

    // ==================== Incoming Frame Handlers ====================

    public void HandleIncomingInputFrame(string sourceNodeId, ReadOnlySpan<byte> payload)
    {
        if (!config.KvmEnabled) return;
        try
        {
            var (ev, text) = InputWire.Decode(payload);
            if (ev.Kind == InputEventKind.EdgeExit)
            {
                // Remote peer hit the return edge back toward us -> reclaim local cursor cleanly!
                var localMetrics = GetLocalScreenMetrics();
                var exitEdge = (ScreenEdge)ev.Flags;
                ScreenEdge reentryEdge = MeshLayoutEngine.Opposite(exitEdge);
                int norm = exitEdge is ScreenEdge.Left or ScreenEdge.Right ? ev.Dy : ev.Dx;
                var warpRel = MeshLayoutEngine.MapEntryPoint(reentryEdge, norm, localMetrics.Width, localMetrics.Height, inset: 28);
                var warpPt = (localMetrics.OriginX + warpRel.X, localMetrics.OriginY + warpRel.Y);
                lock (stateGate) activeKvmTargetNodeId = null;
                kvmHeartbeatTimer?.Dispose();
                kvmHeartbeatTimer = null;
                if (OperatingSystem.IsWindows())
                    kvmBackend?.ExitRemoteCapture(warpPt);
                return;
            }

            if (OperatingSystem.IsWindows() && kvmBackend is not null)
            {
                if (ev.Kind == InputEventKind.EdgeEnter)
                {
                    var entryEdge = (ScreenEdge)ev.Flags;
                    int norm = entryEdge is ScreenEdge.Left or ScreenEdge.Right ? ev.Dy : ev.Dx;
                    kvmBackend.BeginRemoteTargetSession(sourceNodeId, entryEdge, norm);

                    string? pendingOfferId;
                    lock (stateGate)
                    {
                        pendingOfferId = pendingIncomingDragOfferId;
                        pendingIncomingDragOfferId = null;
                    }
                    if (pendingOfferId is not null && incomingOffers.TryGetValue(pendingOfferId, out var pendingState))
                        LaunchIncomingVirtualDropSession(pendingState);
                }
                else
                {
                    kvmBackend.InjectInputEvent(in ev, text);
                }
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke("Ignored malformed KVM input frame: " + ex.Message);
        }
    }

    public async ValueTask<bool> TryHandleMeshMessageAsync(string sourceNodeId, Frame frame, Message message, Connection replyConn, CancellationToken ct)
    {
        switch (message.Type)
        {
            case "mesh.layout.sync":
                if (message.Body.TryGetProperty("nodes", out var nodesEl) && nodesEl.ValueKind == JsonValueKind.Array)
                {
                    var updates = new List<MeshNodePositionUpdate>();
                    foreach (var el in nodesEl.EnumerateArray())
                    {
                        string? nid = el.TryGetProperty("nodeId", out var idEl) ? idEl.GetString() : null;
                        int lx = el.TryGetProperty("layoutX", out var xEl) && xEl.TryGetInt32(out int xv) ? xv : 0;
                        int ly = el.TryGetProperty("layoutY", out var yEl) && yEl.TryGetInt32(out int yv) ? yv : 0;
                        if (!string.IsNullOrWhiteSpace(nid))
                            updates.Add(new MeshNodePositionUpdate(nid, lx, ly));
                    }
                    Layout.ApplyPositions(updates);
                    lock (stateGate)
                    {
                        config.SavedLayout = Layout.Snapshot();
                        SaveConfig();
                    }
                    SyncEdgeDragWindows();
                }
                if (!string.IsNullOrEmpty(message.Id))
                    await replyConn.SendAsync(frame.Channel, Message.Create("ok", WireJson.Object(("synced", true)), replyTo: message.Id), ct);
                return true;

            case "kvm.release":
                if (OperatingSystem.IsWindows())
                    kvmBackend?.ForceReleaseAllInjected();
                if (!string.IsNullOrEmpty(message.Id))
                    await replyConn.SendAsync(frame.Channel, Message.Create("ok", WireJson.Object(("released", true)), replyTo: message.Id), ct);
                return true;

            case "filedrag.offer":
                if (config.FileDragEnabled)
                    HandleIncomingFileDragOffer(sourceNodeId, message.Body);
                if (!string.IsNullOrEmpty(message.Id))
                    await replyConn.SendAsync(frame.Channel, Message.Create("ok", WireJson.Object(("accepted", config.FileDragEnabled)), replyTo: message.Id), ct);
                return true;

            case "filedrag.cancel":
            {
                string? tid = message.Body.TryGetProperty("transferId", out var tEl) ? tEl.GetString() : null;
                if (!string.IsNullOrWhiteSpace(tid))
                    CancelTransfer(tid, broadcast: false);
                return true;
            }

            case "mesh.screen.update":
            {
                var metrics = ParseScreenMetrics(message.Body.TryGetProperty("screenMetrics", out var sm) ? message.Body : WireJson.Read<JsonElement>("{\"screenMetrics\":" + message.Body.GetRawText() + "}"));
                if (meshPeers.TryGetValue(sourceNodeId, out var screenPeer))
                {
                    screenPeer.Screen = metrics;
                    Layout.UpsertNode(new MeshNodeLayout(
                        NodeId: screenPeer.NodeId,
                        Name: screenPeer.Name,
                        DeviceKind: screenPeer.DeviceKind,
                        Role: screenPeer.Role,
                        Width: metrics.Width,
                        Height: metrics.Height,
                        Scale: metrics.Scale,
                        LayoutX: 0,
                        LayoutY: 0,
                        Online: true,
                        IsLocal: false,
                        SupportsKvm: screenPeer.SupportsKvm,
                        SupportsFileDrag: screenPeer.SupportsFileDrag,
                        BulkPort: screenPeer.BulkPort,
                        HostAddress: screenPeer.RemoteAddress,
                        Fingerprint: screenPeer.Fingerprint), preserveSavedPosition: true);
                    SyncEdgeDragWindows();
                }
                if (!string.IsNullOrEmpty(message.Id))
                    await replyConn.SendAsync(frame.Channel, Message.Create("ok", WireJson.Object(("updated", true)), replyTo: message.Id), ct);
                return true;
            }

            case "mesh.capabilities.update":
            {
                if (meshPeers.TryGetValue(sourceNodeId, out var capPeer))
                {
                    var caps = new HashSet<string>(StringComparer.Ordinal);
                    if (message.Body.TryGetProperty("capabilities", out var capsEl) && capsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in capsEl.EnumerateArray())
                            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } cs) caps.Add(cs);
                    }
                    bool kvmCap = caps.Contains("kvm-v1");
                    bool fdCap = caps.Contains("file-drag-v1") || capPeer.SupportsFileDrag;
                    var metrics = message.Body.TryGetProperty("screenMetrics", out _) ? ParseScreenMetrics(message.Body) : capPeer.Screen;
                    capPeer.SupportsKvm = kvmCap;
                    capPeer.SupportsFileDrag = fdCap;
                    capPeer.Screen = metrics;
                    Layout.UpsertNode(new MeshNodeLayout(
                        NodeId: capPeer.NodeId,
                        Name: capPeer.Name,
                        DeviceKind: capPeer.DeviceKind,
                        Role: capPeer.Role,
                        Width: metrics.Width,
                        Height: metrics.Height,
                        Scale: metrics.Scale,
                        LayoutX: 0,
                        LayoutY: 0,
                        Online: true,
                        IsLocal: false,
                        SupportsKvm: kvmCap,
                        SupportsFileDrag: fdCap,
                        BulkPort: capPeer.BulkPort,
                        HostAddress: capPeer.RemoteAddress,
                        Fingerprint: capPeer.Fingerprint), preserveSavedPosition: true);
                    SyncEdgeDragWindows();
                    Log?.Invoke($"Mesh capabilities updated for '{capPeer.Name}': kvm={kvmCap}, fileDrag={fdCap}");
                }
                if (!string.IsNullOrEmpty(message.Id))
                    await replyConn.SendAsync(frame.Channel, Message.Create("ok", WireJson.Object(("updated", true)), replyTo: message.Id), ct);
                return true;
            }

            case "clipboard.sync":
            {
                var wire = WireJson.Read<ClipboardSyncWireMessage>(message.Body);
                bool accepted = false;
                if (wire is not null)
                {
                    accepted = await Clipboard.TryHandleWireMessageAsync(wire, sourceNodeId, ct).ConfigureAwait(false);
                    if (accepted)
                        _ = RelayClipboardToOtherPeersAsync(wire, sourceNodeId, ct);
                }
                if (!string.IsNullOrEmpty(message.Id))
                    await replyConn.SendAsync(frame.Channel, Message.Create("ok", WireJson.Object(("accepted", accepted)), replyTo: message.Id), ct);
                return true;
            }

            case "clipboard.history.paste":
            {
                string? itemId = message.Body.TryGetProperty("itemId", out var iEl) ? iEl.GetString() : null;
                bool ok = !string.IsNullOrWhiteSpace(itemId) && await Clipboard.PasteHistoryItemAsync(itemId!, rebroadcast: false, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(message.Id))
                    await replyConn.SendAsync(frame.Channel, Message.Create("ok", WireJson.Object(("pasted", ok)), replyTo: message.Id), ct);
                return true;
            }

            default:
                return false;
        }
    }

    /// <summary>
    /// Initiates a Smart Hybrid cross-OS file drag offer from local Windows paths to a neighboring peer.
    /// Files &lt;= 25 MiB advertise <c>speculative</c>; files &gt; 25 MiB or directories advertise <c>promise</c>.
    /// Source files are NEVER deleted or modified (strict Copy semantics).
    /// </summary>
    public async Task<BulkDragOfferManifest?> StartOutgoingFileDragAsync(
        string targetNodeId,
        IReadOnlyList<string> localPaths,
        CancellationToken ct)
    {
        if (bulkServer is null || localFingerprint is null || localPaths.Count == 0)
            return null;
        if (!meshPeers.TryGetValue(targetNodeId, out var peer) || !peer.SupportsFileDrag)
            return null;

        string transferId = Guid.NewGuid().ToString("N");
        string hostIp = LanNetworkDiscovery.GetReachableAddresses().FirstOrDefault() ?? "127.0.0.1";
        var manifest = bulkServer.RegisterOffer(transferId, localNodeId, targetNodeId, hostIp, localFingerprint, localPaths);
        if (manifest.Items.Length == 0)
        {
            bulkServer.CancelOffer(transferId);
            return null;
        }

        string label = manifest.Items.Length == 1 ? manifest.Items[0].Name : $"{manifest.Items[0].Name} (+{manifest.Items.Length - 1})";
        transfers[transferId] = new MeshActiveTransferSnapshot(
            transferId, "outgoing", manifest.Mode, label, 0, manifest.TotalBytes,
            manifest.Mode == "speculative" ? "prestreaming" : "promised");

        await peer.Connection.SendAsync(LogicalChannel.Control, Message.Create("filedrag.offer", manifest), ct);
        Log?.Invoke($"File drag offer ({manifest.Mode}, {manifest.Items.Length} item(s), {manifest.TotalBytes} B) -> {peer.Name}");
        return manifest;
    }

    // ==================== Private Helpers ====================

    private void StartOsBackends()
    {
        if (!OperatingSystem.IsWindows()) return;

        kvmBackend = new WindowsKvmBackend(Layout, localNodeId);
        kvmBackend.UpdateSettings(
            config.EdgeDwellMs,
            config.CornerDeadZonePx,
            config.AllowCornerCrossing,
            config.ScrollSensitivity,
            config.QuickJumpHotkeyEnabled);
        kvmBackend.Log += msg => Log?.Invoke(msg);
        kvmBackend.EdgeCrossed += OnLocalEdgeCrossed;
        kvmBackend.CapturedInput += OnLocalCapturedInput;
        kvmBackend.FailsafeReleased += OnLocalFailsafeReleased;
        kvmBackend.ReturnEdgeHit += OnRemoteTargetReturnEdgeHit;
        kvmBackend.ScreenMetricsChanged += _ => RefreshLocalLayoutNode(broadcastIfChanged: true);
        kvmBackend.QuickJumpHotkeyPressed += ToggleQuickJumpToFirstRemotePeer;
        kvmBackend.Start();

        fileDragBackend = new WindowsFileDragBackend();
        fileDragBackend.Log += msg => Log?.Invoke(msg);
        fileDragBackend.EdgeFilesDragged += OnLocalEdgeFilesDragged;
        SyncEdgeDragWindows();

        clipboardWatcher = new WindowsClipboardWatcher();
        clipboardWatcher.Log += msg => Log?.Invoke(msg);
        clipboardWatcher.ClipboardChanged += (text, png) =>
        {
            _ = Clipboard.OnLocalClipboardChangedAsync(text, png);
        };
        Clipboard.ApplyLocalText = txt => clipboardWatcher.WriteText(txt);
        Clipboard.ApplyLocalPng = bytes => clipboardWatcher.WritePng(bytes);
        clipboardWatcher.Start();
    }

    private void SyncEdgeDragWindows()
    {
        if (!enableOsHooks || !OperatingSystem.IsWindows()) return;
        kvmBackend?.SetEdgeDwellActive(config.KvmEnabled && meshPeers.Values.Any(p => p.SupportsKvm));
        if (fileDragBackend is null) return;
        if (!config.FileDragEnabled)
        {
            fileDragBackend.Stop();
            return;
        }
        var edges = Layout.GetActiveNeighborEdges(localNodeId, requireFileDrag: true);
        if (edges.Length == 0)
            fileDragBackend.Stop();
        else
            fileDragBackend.Start(edges);
    }

    private async Task BroadcastClipboardMessageAsync(ClipboardSyncWireMessage wire, CancellationToken ct)
    {
        var msg = Message.Create("clipboard.sync", wire);
        foreach (var peer in meshPeers.Values)
        {
            if (string.Equals(peer.NodeId, wire.OriginDeviceId, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                await peer.Connection.SendAsync(LogicalChannel.Control, msg, ct).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private async Task RelayClipboardToOtherPeersAsync(ClipboardSyncWireMessage wire, string sourceNodeId, CancellationToken ct)
    {
        var msg = Message.Create("clipboard.sync", wire);
        foreach (var peer in meshPeers.Values)
        {
            if (string.Equals(peer.NodeId, sourceNodeId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(peer.NodeId, wire.OriginDeviceId, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                await peer.Connection.SendAsync(LogicalChannel.Control, msg, ct).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private (string BulkHost, int BulkPort, string Fingerprint)? RegisterClipboardBulkOffer(string transferId, string localPath)
    {
        if (bulkServer is null || localFingerprint is null)
            return null;
        string hostIp = LanNetworkDiscovery.GetReachableAddresses().FirstOrDefault() ?? "127.0.0.1";
        var manifest = bulkServer.RegisterOffer(transferId, localNodeId, "*", hostIp, localFingerprint, [localPath]);
        return (manifest.BulkHost, manifest.BulkPort, manifest.Fingerprint);
    }

    private async Task<byte[]?> PullRemoteClipboardImageAsync(
        string originNodeId,
        string transferId,
        long totalBytes,
        string? bulkHost,
        int bulkPort,
        string? fingerprint,
        CancellationToken ct)
    {
        if (totalBytes <= 0 || totalBytes > WindowsClipboardWatcher.MaxImageBytes)
            return null;
        if (!meshPeers.TryGetValue(originNodeId, out var peer))
            return null;
        string host = !string.IsNullOrWhiteSpace(bulkHost) ? bulkHost! : peer.RemoteAddress;
        int port = bulkPort > 0 ? bulkPort : peer.BulkPort;
        string fp = !string.IsNullOrWhiteSpace(fingerprint) ? fingerprint! : (peer.Fingerprint ?? "");
        if (port <= 0 || string.IsNullOrWhiteSpace(fp))
            return null;

        string tmpFile = Path.Combine(stagingRoot, "clip-pull-" + Guid.NewGuid().ToString("N") + ".png");
        Directory.CreateDirectory(stagingRoot);
        try
        {
            _ = await BulkTlsClient.PullItemAsync(
                host, port, fp, peer.SessionKey,
                localNodeId, localName, transferId, 0, false, tmpFile, null, ct).ConfigureAwait(false);
            if (File.Exists(tmpFile))
                return await File.ReadAllBytesAsync(tmpFile, ct).ConfigureAwait(false);
            return null;
        }
        finally
        {
            try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
        }
    }

    private void OnLocalEdgeCrossed(EdgeCrossingDecision decision)
    {
        if (!config.KvmEnabled || !meshPeers.TryGetValue(decision.TargetNodeId, out var peer) || !peer.SupportsKvm)
            return;

        bool swap = config.SwapCtrlCmdForMac && string.Equals(peer.DeviceKind, "macos", StringComparison.OrdinalIgnoreCase);
        lock (stateGate) activeKvmTargetNodeId = peer.NodeId;

        bool cancelLocalDrag = (Environment.TickCount64 - Interlocked.Read(ref lastLocalEdgeDragTickMs)) <= 3000;
        bool leftHeld = OperatingSystem.IsWindows() && (kvmBackend?.EnterRemoteCapture(peer.NodeId, swap, cancelLocalDrag) ?? false);

        ulong nowUs = MonotonicUs();
        byte[] enterFrame = InputWire.Encode(new InputEvent(
            InputEventKind.EdgeEnter,
            Flags: (ushort)decision.EntryEdge,
            HidUsage: 0,
            Modifiers: InputModifiers.None,
            Dx: decision.EntryEdge is ScreenEdge.Top or ScreenEdge.Bottom ? decision.NormalizedCoordinate : 0,
            Dy: decision.EntryEdge is ScreenEdge.Left or ScreenEdge.Right ? decision.NormalizedCoordinate : 0,
            EventTimeUs: nowUs));
        _ = SendInputFrameBestEffortAsync(peer.Connection, enterFrame);

        if (leftHeld)
        {
            byte[] lmbDown = InputWire.Encode(new InputEvent(
                InputEventKind.MouseButton,
                Flags: (ushort)InputEventFlags.Pressed,
                HidUsage: MouseButtonId.Left,
                EventTimeUs: nowUs));
            _ = SendInputFrameBestEffortAsync(peer.Connection, lmbDown);
        }

        kvmHeartbeatTimer?.Dispose();
        kvmHeartbeatTimer = new Timer(_ => SendKvmHeartbeat(peer.NodeId), null, 150, 150);
        Log?.Invoke($"KVM control crossed {decision.ExitEdge} -> '{peer.Name}' ({peer.DeviceKind})");
    }

    private void OnLocalCapturedInput(InputEvent ev, string? text)
    {
        string? targetId;
        lock (stateGate) targetId = activeKvmTargetNodeId;
        if (targetId is null || !meshPeers.TryGetValue(targetId, out var peer))
            return;

        byte[] payload = InputWire.Encode(in ev, text);
        _ = SendInputFrameBestEffortAsync(peer.Connection, payload);
    }

    private void OnLocalFailsafeReleased()
    {
        Log?.Invoke("KVM fail-safe hotkey triggered (Ctrl+Alt+Home or double Scroll Lock) — released local capture.");
        ReleaseKvmControl();
    }

    private void OnRemoteTargetReturnEdgeHit(ScreenEdge edge, int normalizedCoord)
    {
        byte[] exitFrame = InputWire.Encode(new InputEvent(
            InputEventKind.EdgeExit,
            Flags: (ushort)edge,
            Dx: edge is ScreenEdge.Top or ScreenEdge.Bottom ? normalizedCoord : 0,
            Dy: edge is ScreenEdge.Left or ScreenEdge.Right ? normalizedCoord : 0,
            EventTimeUs: MonotonicUs()));
        foreach (var peer in meshPeers.Values)
        {
            if (peer.SupportsKvm)
                _ = SendInputFrameBestEffortAsync(peer.Connection, exitFrame);
        }
    }

    private void SendKvmHeartbeat(string targetNodeId)
    {
        string? active;
        lock (stateGate) active = activeKvmTargetNodeId;
        if (!string.Equals(active, targetNodeId, StringComparison.OrdinalIgnoreCase)) return;
        if (!meshPeers.TryGetValue(targetNodeId, out var peer))
        {
            ReleaseKvmControl();
            return;
        }
        byte[] hb = InputWire.Encode(new InputEvent(InputEventKind.Heartbeat, EventTimeUs: MonotonicUs()));
        _ = SendInputFrameBestEffortAsync(peer.Connection, hb);
    }

    private void OnLocalEdgeFilesDragged(ScreenEdge edge, string[] paths, int cursorX, int cursorY)
    {
        var metrics = GetLocalScreenMetrics();
        var decision = Layout.ResolveEdgeCrossing(
            localNodeId, edge, cursorX - metrics.OriginX, cursorY - metrics.OriginY, cornerDeadZonePx: 0, requireFileDrag: true);
        if (decision is null) return;
        Interlocked.Exchange(ref lastLocalEdgeDragTickMs, Environment.TickCount64);
        _ = Task.Run(async () =>
        {
            try
            {
                await StartOutgoingFileDragAsync(decision.TargetNodeId, paths, CancellationToken.None);
            }
            catch (Exception ex)
            {
                Log?.Invoke("Edge file drag offer failed: " + ex.Message);
            }
        });
    }

    private void HandleIncomingFileDragOffer(string sourceNodeId, JsonElement body)
    {
        var offer = WireJson.Read<BulkDragOfferManifest>(body);
        if (offer is null || offer.Items.Length == 0 || !meshPeers.TryGetValue(sourceNodeId, out var peer))
            return;

        bool pushMode = (body.TryGetProperty("pushMode", out var pmEl) && pmEl.ValueKind == JsonValueKind.True) ||
                        string.Equals(offer.Mode, "push", StringComparison.OrdinalIgnoreCase);
        bool autoSave = body.TryGetProperty("autoSave", out var asEl) && asEl.ValueKind == JsonValueKind.True;

        string stageDir = Path.Combine(stagingRoot, BulkPathGuard.SanitizeItemName(offer.TransferId));
        Directory.CreateDirectory(stageDir);
        var cts = new CancellationTokenSource();
        var state = new IncomingTransferState
        {
            Offer = offer,
            SourcePeer = peer,
            StagingDir = stageDir,
            Cts = cts,
            PushMode = pushMode,
            AutoSave = autoSave
        };
        incomingOffers[offer.TransferId] = state;

        string label = offer.Items.Length == 1 ? offer.Items[0].Name : $"{offer.Items[0].Name} (+{offer.Items.Length - 1})";
        transfers[offer.TransferId] = new MeshActiveTransferSnapshot(
            offer.TransferId, "incoming", pushMode ? "push" : offer.Mode, label, 0, offer.TotalBytes,
            (pushMode || offer.Mode == "speculative") ? "prestreaming" : "promised");

        if (pushMode)
        {
            for (int i = 0; i < offer.Items.Length; i++)
            {
                int idx = i;
                var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                state.PushWaiters[idx] = tcs;
                state.MaterializedItems[idx] = tcs.Task;
            }
            if (autoSave)
                return;
        }
        else if (string.Equals(offer.Mode, "speculative", StringComparison.OrdinalIgnoreCase))
        {
            for (int i = 0; i < offer.Items.Length; i++)
            {
                int idx = i;
                state.MaterializedItems[idx] = PullIncomingItemAsync(state, idx, cts.Token);
            }
        }

        // Launch true native OS OLE DoDragDrop session once cursor has entered from the remote OS
        // (or immediately if already being controlled remotely / LMB held) so DoDragDrop tracks at the entry edge.
        if (enableOsHooks && OperatingSystem.IsWindows() && fileDragBackend is not null)
        {
            if ((kvmBackend?.IsBeingControlledRemotely ?? false) || WindowsKvmBackend.IsLeftMouseButtonDown())
            {
                LaunchIncomingVirtualDropSession(state);
            }
            else
            {
                lock (stateGate) pendingIncomingDragOfferId = offer.TransferId;
            }
        }
    }

    private async Task HandleIncomingBulkPushAsync(
        string transferId,
        int itemIndex,
        bool isDirectory,
        Stream sslStream,
        CancellationToken ct)
    {
        if (transferId.StartsWith("clip-", StringComparison.OrdinalIgnoreCase) && !incomingOffers.ContainsKey(transferId))
        {
            Directory.CreateDirectory(stagingRoot);
            string clipTmp = Path.Combine(stagingRoot, BulkPathGuard.SanitizeItemName(transferId) + ".png");
            try
            {
                await BulkStreamProtocol.ReadFileAsync(sslStream, clipTmp, null, ct).ConfigureAwait(false);
                if (File.Exists(clipTmp))
                {
                    byte[] png = await File.ReadAllBytesAsync(clipTmp, ct).ConfigureAwait(false);
                    await Clipboard.ApplyReceivedImageBytesAsync("remote", "Peer", transferId, png, null, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                try { if (File.Exists(clipTmp)) File.Delete(clipTmp); } catch { }
            }
            return;
        }

        if (!incomingOffers.TryGetValue(transferId, out var state) ||
            itemIndex < 0 || itemIndex >= state.Offer.Items.Length)
        {
            throw new InvalidDataException($"Unknown incoming push offer or item index: {transferId}[{itemIndex}]");
        }

        var item = state.Offer.Items[itemIndex];
        string safeName = BulkPathGuard.SanitizeItemName(item.Name);
        string destPath = Path.Combine(state.StagingDir, safeName);

        if (transfers.TryGetValue(transferId, out var cur))
            transfers[transferId] = cur with { State = "transferring" };

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, state.Cts.Token);
            string sha = (isDirectory || item.IsDirectory)
                ? await BulkStreamProtocol.ReadDirectoryStreamAsync(sslStream, destPath, bytes =>
                {
                    if (transfers.TryGetValue(transferId, out var snap))
                        transfers[transferId] = snap with { BytesTransferred = bytes, State = "transferring" };
                }, linked.Token)
                : await BulkStreamProtocol.ReadFileAsync(sslStream, destPath, bytes =>
                {
                    if (transfers.TryGetValue(transferId, out var snap))
                        transfers[transferId] = snap with { BytesTransferred = bytes, State = "transferring" };
                }, linked.Token);

            state.PushWaiters.GetOrAdd(itemIndex, _ => new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously))
                .TrySetResult(destPath);

            int completed = Interlocked.Increment(ref state.CompletedPushCount);
            if (state.AutoSave && completed >= state.Offer.Items.Length)
            {
                string dropRoot = !string.IsNullOrWhiteSpace(AutoSaveDropDirectoryOverride)
                    ? AutoSaveDropDirectoryOverride!
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "BackThreadDrop");
                var savedNames = SaveStagedItemsToFolder(state.StagingDir, state.Offer.Items, dropRoot);
                incomingOffers.TryRemove(transferId, out _);
                ScheduleStagingCleanup(state.StagingDir, TimeSpan.FromSeconds(15));
                if (transfers.TryGetValue(transferId, out var done))
                    transfers[transferId] = done with { BytesTransferred = Math.Max(done.BytesTransferred, state.Offer.TotalBytes), State = "completed", Sha256Hex = sha };
                Log?.Invoke($"Received from peer into {dropRoot}: {string.Join(", ", savedNames)} (sha256: {sha[..12]}…)");
            }
            else if (transfers.TryGetValue(transferId, out var ready))
            {
                transfers[transferId] = ready with { BytesTransferred = Math.Max(ready.BytesTransferred, item.Size), State = state.AutoSave ? "transferring" : "completed", Sha256Hex = sha };
            }
        }
        catch (Exception ex)
        {
            if (state.PushWaiters.TryGetValue(itemIndex, out var waiter))
                waiter.TrySetException(ex);
            if (transfers.TryGetValue(transferId, out var fail))
                transfers[transferId] = fail with { State = "failed", Error = ex.Message };
            throw;
        }
    }

    private static List<string> SaveStagedItemsToFolder(string stagingDir, BulkDragItemManifest[] items, string destinationRoot)
    {
        Directory.CreateDirectory(destinationRoot);
        var saved = new List<string>(items.Length);
        foreach (var item in items)
        {
            string safeName = BulkPathGuard.SanitizeItemName(item.Name);
            string src = Path.Combine(stagingDir, safeName);
            if (!File.Exists(src) && !Directory.Exists(src)) continue;

            string dst = Path.Combine(destinationRoot, safeName);
            if (File.Exists(dst) || Directory.Exists(dst))
            {
                string stem = Path.GetFileNameWithoutExtension(safeName);
                string ext = Path.GetExtension(safeName);
                int suffix = 1;
                while (suffix < 500)
                {
                    string candidate = Path.Combine(destinationRoot, $"{stem} ({suffix}){ext}");
                    if (!File.Exists(candidate) && !Directory.Exists(candidate))
                    {
                        dst = candidate;
                        break;
                    }
                    suffix++;
                }
            }

            if (File.Exists(src))
                File.Copy(src, dst, overwrite: true);
            else if (Directory.Exists(src))
                CopyDirectoryRecursive(src, dst);

            saved.Add(Path.GetFileName(dst));
        }
        return saved;
    }

    private static void CopyDirectoryRecursive(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.GetFiles(srcDir))
            File.Copy(file, Path.Combine(dstDir, Path.GetFileName(file)), overwrite: true);
        foreach (string sub in Directory.GetDirectories(srcDir))
            CopyDirectoryRecursive(sub, Path.Combine(dstDir, Path.GetFileName(sub)));
    }

    private void LaunchIncomingVirtualDropSession(IncomingTransferState state)
    {
        if (!enableOsHooks || !OperatingSystem.IsWindows() || fileDragBackend is null)
            return;

        fileDragBackend.StartNativeVirtualDropSession(
            state.Offer,
            openItemStreamAsync: async (idx, token) =>
            {
                string filePath = await state.MaterializedItems.GetOrAdd(idx, i => PullIncomingItemAsync(state, i, token));
                return new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
            },
            materializeDirectoryAsync: (idx, token) =>
                state.MaterializedItems.GetOrAdd(idx, i => PullIncomingItemAsync(state, i, token)),
            onCompleted: outcome =>
            {
                if (transfers.TryGetValue(state.Offer.TransferId, out var snap))
                    transfers[state.Offer.TransferId] = snap with { State = outcome == "dropped" ? "completed" : outcome };
                ScheduleStagingCleanup(state.StagingDir, TimeSpan.FromMinutes(5));
            },
            state.Cts.Token);
    }

    private static void PruneStaleStagingDirs(string root, TimeSpan maxAge)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            DateTime cutoff = DateTime.UtcNow - maxAge;
            foreach (string dir in Directory.GetDirectories(root))
            {
                try
                {
                    if (Directory.GetCreationTimeUtc(dir) < cutoff)
                        Directory.Delete(dir, recursive: true);
                }
                catch { }
            }
        }
        catch { }
    }

    private static void ScheduleStagingCleanup(string dir, TimeSpan delay)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay).ConfigureAwait(false);
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch { }
        });
    }

    private async Task<string> PullIncomingItemAsync(IncomingTransferState state, int itemIndex, CancellationToken ct)
    {
        var item = state.Offer.Items[itemIndex];
        string safeName = BulkPathGuard.SanitizeItemName(item.Name);
        string destPath = Path.Combine(state.StagingDir, safeName);
        int port = state.Offer.BulkPort > 0 ? state.Offer.BulkPort : state.SourcePeer.BulkPort;
        string fp = !string.IsNullOrWhiteSpace(state.Offer.Fingerprint) ? state.Offer.Fingerprint : (state.SourcePeer.Fingerprint ?? "");

        var candidateHosts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(state.SourcePeer.RemoteAddress) &&
            !state.SourcePeer.RemoteAddress.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            candidateHosts.Add(state.SourcePeer.RemoteAddress);
        if (!string.IsNullOrWhiteSpace(state.Offer.BulkHost) &&
            !candidateHosts.Contains(state.Offer.BulkHost, StringComparer.OrdinalIgnoreCase))
            candidateHosts.Add(state.Offer.BulkHost);
        if (candidateHosts.Count == 0)
            candidateHosts.Add("127.0.0.1");

        if (transfers.TryGetValue(state.Offer.TransferId, out var cur))
            transfers[state.Offer.TransferId] = cur with { State = "transferring" };

        try
        {
            string? sha = null;
            Exception? lastError = null;
            foreach (string host in candidateHosts)
            {
                try
                {
                    sha = await BulkTlsClient.PullItemAsync(
                        host, port, fp, state.SourcePeer.SessionKey,
                        localNodeId, localName,
                        state.Offer.TransferId, itemIndex, item.IsDirectory, destPath,
                        bytes =>
                        {
                            if (transfers.TryGetValue(state.Offer.TransferId, out var snap))
                                transfers[state.Offer.TransferId] = snap with { BytesTransferred = bytes, State = "transferring" };
                        },
                        ct);
                    break;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    lastError = ex;
                }
            }

            if (sha is null)
                throw lastError ?? new IOException("No reachable Bulk TLS host for incoming file drag.");

            if (transfers.TryGetValue(state.Offer.TransferId, out var done))
                transfers[state.Offer.TransferId] = done with { BytesTransferred = Math.Max(done.BytesTransferred, item.Size), State = "completed", Sha256Hex = sha };
            return destPath;
        }
        catch (Exception ex)
        {
            if (transfers.TryGetValue(state.Offer.TransferId, out var fail))
                transfers[state.Offer.TransferId] = fail with { State = ct.IsCancellationRequested ? "cancelled" : "failed", Error = ex.Message };
            throw;
        }
    }

    // ==================== Outbound Peer Client Loop ====================

    private void StartPeerClientLoop()
    {
        StopPeerClientLoop();
        peerClientCts = new CancellationTokenSource();
        var token = peerClientCts.Token;
        peerClientTask = Task.Run(() => RunPeerClientLoopAsync(token), CancellationToken.None);
    }

    private void StopPeerClientLoop()
    {
        var cts = peerClientCts;
        peerClientCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private async Task RunPeerClientLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            MeshMasterProfile? master;
            lock (stateGate)
            {
                master = savedMasters.FirstOrDefault(m => string.Equals(m.PcId, config.ActiveMasterPcId, StringComparison.OrdinalIgnoreCase))
                    ?? savedMasters.FirstOrDefault();
            }

            if (master is null)
            {
                lock (stateGate)
                {
                    peerClientState = "unpaired";
                    peerClientError = "Pair with a Windows or macOS Master first.";
                }
                try { await Task.Delay(2000, ct); } catch { break; }
                continue;
            }

            byte[] masterKey;
            try { masterKey = Convert.FromHexString(master.SessionKeyHex); }
            catch
            {
                lock (stateGate) { peerClientState = "error"; peerClientError = "Invalid saved Master session key"; }
                try { await Task.Delay(5000, ct); } catch { break; }
                continue;
            }

            // Build candidate hosts: discovered mDNS IP for this pcId first, then saved hosts.
            var hosts = new List<string>();
            var mdnsMatch = mdnsBrowser?.Snapshot().FirstOrDefault(h => string.Equals(h.PcId, master.PcId, StringComparison.OrdinalIgnoreCase));
            if (mdnsMatch is not null) hosts.Add(mdnsMatch.HostAddress);
            foreach (string h in master.Hosts)
                if (!hosts.Contains(h, StringComparer.OrdinalIgnoreCase)) hosts.Add(h);

            bool connectedOnce = false;
            foreach (string host in hosts)
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    lock (stateGate) { peerClientState = "connecting"; peerClientError = null; }
                    var (tcp, ssl) = await LanTlsServer.ConnectPinnedClientAsync(host, master.Port, master.Fingerprint, ct);
                    await using var _ = ssl;
                    using var __ = tcp;
                    await LanTlsServer.AuthenticatePeerClientAsync(ssl, masterKey, localNodeId, localName, "windows", ct);

                    await using var conn = new Connection(ssl);
                    connectedOnce = true;
                    lock (stateGate)
                    {
                        peerClientState = "connected";
                        connectedMasterPcId = master.PcId;
                        connectedMasterName = master.PcName;
                        peerClientError = null;
                    }
                    Log?.Invoke($"Peer Client connected to Master '{master.PcName}' ({host}:{master.Port})");

                    try
                    {
                        await conn.RunAsync(async (frame, message, token) =>
                        {
                            if (frame.Channel == LogicalChannel.Input)
                            {
                                HandleIncomingInputFrame(master.PcId, frame.Payload);
                                return;
                            }
                            if (frame.Channel == LogicalChannel.Audio)
                            {
                                peerAudioRenderer?.EnqueuePcm(frame.Payload);
                                return;
                            }
                            if (message is null) return;

                            if (message.Type == "hello")
                            {
                                var metrics = GetLocalScreenMetrics();
                                RegisterPeerFromHello(master.PcId, master.PcName, host, conn, message.Body, masterKey, master.Fingerprint, broadcastLayout: false);
                                await conn.SendAsync(LogicalChannel.Control, Message.Create("ok", WireJson.Object(
                                    ("agent", "BackThread.WindowsPeer"),
                                    ("deviceId", localNodeId),
                                    ("deviceName", localName),
                                    ("deviceKind", "windows"),
                                    ("role", "Peer"),
                                    ("bulkPort", BulkPort),
                                    ("fingerprint", localFingerprint),
                                    ("screenMetrics", metrics),
                                    ("capabilities", new[] { "mesh-peer-v1", "kvm-v1", "file-drag-v1", "audio-receiver-v1", "surround-v1" })), replyTo: message.Id), token);
                                return;
                            }

                            if (await TryHandlePeerAudioMessageAsync(frame, message, conn, token))
                                return;

                            if (await TryHandleMeshMessageAsync(master.PcId, frame, message, conn, token))
                                return;

                            if (!string.IsNullOrEmpty(message.Id))
                                await conn.SendAsync(frame.Channel, Message.Create("ok", WireJson.Object(), replyTo: message.Id), token);
                        }, ct);
                    }
                    finally
                    {
                        StopPeerSourceCapture();
                        peerAudioRenderer?.Stop();
                        UnregisterPeer(master.PcId);
                        lock (stateGate)
                        {
                            connectedMasterPcId = null;
                            connectedMasterName = null;
                            peerClientState = "reconnecting";
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    lock (stateGate)
                    {
                        peerClientState = "reconnecting";
                        peerClientError = ex.Message;
                    }
                }
            }

            try { await Task.Delay(connectedOnce ? 1000 : 3000, ct); } catch { break; }
        }
    }

    private async Task<bool> TryHandlePeerAudioMessageAsync(Frame frame, Message m, Connection conn, CancellationToken ct)
    {
        switch (m.Type)
        {
            case "audio.start":
            {
                int primeMs = m.Body.TryGetProperty("primeMs", out var pEl) && pEl.TryGetInt32(out int pm) ? pm : 50;
                int ringMs = m.Body.TryGetProperty("ringCapacityMs", out var rEl) && rEl.TryGetInt32(out int rm) ? rm : 400;
                if (peerAudioRenderer is not null)
                {
                    peerAudioRenderer.ConfigureStream(primeMs, ringMs);
                    peerAudioRenderer.Start();
                }
                if (!string.IsNullOrEmpty(m.Id))
                    await conn.SendAsync(frame.Channel, Message.Create("ok", WireJson.Object(("ready", true)), replyTo: m.Id), ct);
                return true;
            }
            case "audio.stop":
                peerAudioRenderer?.Stop();
                if (!string.IsNullOrEmpty(m.Id))
                    await conn.SendAsync(frame.Channel, Message.Create("ok", WireJson.Object(("stopped", true)), replyTo: m.Id), ct);
                return true;
            case "audio.volume":
            {
                float gain = m.Body.TryGetProperty("value", out var vEl) && vEl.TryGetDouble(out double dv) ? (float)dv : 1.0f;
                bool muted = m.Body.TryGetProperty("muted", out var muEl) && muEl.ValueKind == JsonValueKind.True;
                peerAudioRenderer?.SetGain(gain, muted);
                if (!string.IsNullOrEmpty(m.Id))
                    await conn.SendAsync(frame.Channel, Message.Create("ok", WireJson.Object(("value", gain), ("muted", muted)), replyTo: m.Id), ct);
                return true;
            }
            case "audio.sync.ping":
            {
                long t2Us = (long)MonotonicUs();
                double hwMs = peerAudioRenderer?.HardwareOutputLatencyMs ?? 24.0;
                long t3Us = (long)MonotonicUs();
                if (!string.IsNullOrEmpty(m.Id))
                {
                    await conn.SendAsync(frame.Channel, Message.Create("ok", WireJson.Object(
                        ("t1HostSendUs", m.Body.TryGetProperty("t1HostSendUs", out var t1El) && t1El.TryGetInt64(out long t1) ? t1 : 0L),
                        ("t2DeviceRecvUs", t2Us),
                        ("t3DeviceSendUs", t3Us),
                        ("clockGeneration", 1),
                        ("hardwareOutputLatencyMs", hwMs)), replyTo: m.Id), ct);
                }
                return true;
            }
            case "audio.stats":
            {
                if (!string.IsNullOrEmpty(m.Id))
                {
                    long bufBytes = peerAudioRenderer is not null ? (long)Math.Round(peerAudioRenderer.BufferedMs * 192.0) : 0L;
                    await conn.SendAsync(frame.Channel, Message.Create("ok", WireJson.Object(
                        ("bufferedBytes", bufBytes),
                        ("droppedBytes", peerAudioRenderer?.DroppedBytes ?? 0L),
                        ("silenceBytes", peerAudioRenderer?.SilenceBytes ?? 0L),
                        ("hardwareOutputLatencyMs", peerAudioRenderer?.HardwareOutputLatencyMs ?? 24.0),
                        ("routeTypes", new[] { "DesktopSpeakers" })), replyTo: m.Id), ct);
                }
                return true;
            }
            case "audio.sync.config":
            {
                bool en = m.Body.TryGetProperty("enabled", out var eEl) && eEl.ValueKind == JsonValueKind.True;
                int delayMs = m.Body.TryGetProperty("additionalDelayMs", out var dEl) && dEl.TryGetInt32(out int d) ? d : 0;
                peerAudioRenderer?.SetSyncAdditionalDelayMs(delayMs, en);
                if (!string.IsNullOrEmpty(m.Id))
                    await conn.SendAsync(frame.Channel, Message.Create("ok", WireJson.Object(("enabled", en), ("additionalDelayMs", delayMs)), replyTo: m.Id), ct);
                return true;
            }
            case "audio.surround.config":
            {
                string? roleName = m.Body.TryGetProperty("role", out var rEl) ? rEl.GetString() : "stereo";
                var role = SpatialSpeakerRoleExtensions.Parse(roleName);
                peerAudioRenderer?.SetSpatialRole(role);
                if (m.Body.TryGetProperty("gain", out var gEl) && gEl.TryGetDouble(out double gv))
                {
                    bool muted = m.Body.TryGetProperty("muted", out var muEl) && muEl.ValueKind == JsonValueKind.True;
                    peerAudioRenderer?.SetGain((float)gv, muted);
                }
                if (m.Body.TryGetProperty("additionalDelayMs", out var dEl) && dEl.TryGetInt32(out int dm))
                {
                    bool syncEn = !m.Body.TryGetProperty("syncEnabled", out var sEl) || sEl.ValueKind == JsonValueKind.True;
                    peerAudioRenderer?.SetSyncAdditionalDelayMs(dm, syncEn);
                }
                if (!string.IsNullOrEmpty(m.Id))
                    await conn.SendAsync(frame.Channel, Message.Create("ok", WireJson.Object(("role", role.ToWireName())), replyTo: m.Id), ct);
                return true;
            }
            case "audio.surround.test":
            {
                int freqHz = m.Body.TryGetProperty("freqHz", out var fEl) && fEl.TryGetInt32(out int f) ? f : 659;
                int durMs = m.Body.TryGetProperty("durationMs", out var dEl) && dEl.TryGetInt32(out int d) ? d : 350;
                if (peerAudioRenderer is not null)
                {
                    peerAudioRenderer.Start();
                    peerAudioRenderer.PlayTing(freqHz, durMs);
                }
                if (!string.IsNullOrEmpty(m.Id))
                    await conn.SendAsync(frame.Channel, Message.Create("ok", WireJson.Object(("playing", true)), replyTo: m.Id), ct);
                return true;
            }
            case "audio.source.select":
            {
                bool active = m.Body.TryGetProperty("enabled", out var eEl) && eEl.ValueKind == JsonValueKind.True;
                if (active)
                {
                    peerAudioRenderer?.Stop();
                    StartPeerSourceCapture(conn);
                }
                else
                {
                    StopPeerSourceCapture();
                }
                if (!string.IsNullOrEmpty(m.Id))
                    await conn.SendAsync(frame.Channel, Message.Create("ok", WireJson.Object(("capturing", active)), replyTo: m.Id), ct);
                return true;
            }
            default:
                return false;
        }
    }

    private void StartPeerSourceCapture(Connection conn)
    {
        StopPeerSourceCapture();
        if (!OperatingSystem.IsWindows())
            return;

        peerSourceCaptureCts = new CancellationTokenSource();
        var ct = peerSourceCaptureCts.Token;
        peerSourceCaptureTask = Task.Run(() =>
        {
            const int FrameBytes = PcmRing.BytesPer10Ms;
            byte[] acc = new byte[FrameBytes];
            int accLen = 0;

            LoopbackBridge.RunRawCapture(pcm =>
            {
                if (ct.IsCancellationRequested) return;
                int off = 0;
                while (off < pcm.Length)
                {
                    int take = Math.Min(FrameBytes - accLen, pcm.Length - off);
                    pcm.Slice(off, take).CopyTo(acc.AsSpan(accLen));
                    accLen += take;
                    off += take;
                    if (accLen == FrameBytes)
                    {
                        byte[] copy = new byte[FrameBytes];
                        Buffer.BlockCopy(acc, 0, copy, 0, FrameBytes);
                        conn.SendFrameAsync(LogicalChannel.Audio, copy, MonotonicUs(), ct).GetAwaiter().GetResult();
                        accLen = 0;
                    }
                }
            }, ct);
        }, ct);
    }

    private void StopPeerSourceCapture()
    {
        var cts = peerSourceCaptureCts;
        peerSourceCaptureCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        peerSourceCaptureTask = null;
    }

    private async Task BroadcastLayoutSyncAsync(CancellationToken ct)
    {
        var nodes = Layout.Snapshot().Select(n => WireJson.Object(
            ("nodeId", n.NodeId), ("layoutX", n.LayoutX), ("layoutY", n.LayoutY))).ToArray();
        foreach (var peer in meshPeers.Values)
        {
            try
            {
                int[] edges = [.. Layout.GetActiveNeighborEdges(peer.NodeId).Select(e => (int)e)];
                var body = WireJson.Object(("nodes", nodes), ("activeEdges", edges), ("rightClickAction", config.RightClickAction));
                await peer.Connection.SendAsync(LogicalChannel.Control, Message.Create("mesh.layout.sync", body), ct);
            }
            catch { }
        }
    }

    private void RefreshLocalLayoutNode(bool broadcastIfChanged = false)
    {
        var prev = Layout.GetNode(localNodeId);
        int prevW = prev?.Width ?? 0;
        int prevH = prev?.Height ?? 0;
        var metrics = GetLocalScreenMetrics();
        Layout.UpsertNode(new MeshNodeLayout(
            NodeId: localNodeId,
            Name: localName,
            DeviceKind: "windows",
            Role: config.Role,
            Width: metrics.Width,
            Height: metrics.Height,
            Scale: metrics.Scale,
            LayoutX: 0,
            LayoutY: 0,
            Online: true,
            IsLocal: true,
            SupportsKvm: config.KvmEnabled,
            SupportsFileDrag: config.FileDragEnabled,
            BulkPort: BulkPort,
            Fingerprint: localFingerprint,
            Monitors: metrics.Monitors), preserveSavedPosition: true);

        bool dimsChanged = prev is not null &&
            (prevW != metrics.Width || prevH != metrics.Height ||
             !((prev.Monitors ?? []).AsSpan().SequenceEqual(metrics.Monitors ?? [])));
        bool moved = Layout.ResolveOverlapsWithNode(localNodeId, prevW, prevH);
        if (dimsChanged || moved)
        {
            lock (stateGate)
            {
                config.SavedLayout = Layout.Snapshot();
                SaveConfig();
            }
            SyncEdgeDragWindows();
            if (broadcastIfChanged)
                _ = BroadcastLayoutSyncAsync(CancellationToken.None);
        }
    }

    private static ScreenMetricsSnapshot ParseScreenMetrics(JsonElement body)
    {
        if (body.TryGetProperty("screenMetrics", out var sm) && sm.ValueKind == JsonValueKind.Object)
        {
            int w = sm.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out int wv) && wv > 0 ? wv : 1920;
            int h = sm.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out int hv) && hv > 0 ? hv : 1080;
            double s = sm.TryGetProperty("scale", out var sEl) && sEl.TryGetDouble(out double sv) && sv > 0 ? sv : 1.0;
            int ox = sm.TryGetProperty("originX", out var oxEl) && oxEl.TryGetInt32(out int oxv) ? oxv : 0;
            int oy = sm.TryGetProperty("originY", out var oyEl) && oyEl.TryGetInt32(out int oyv) ? oyv : 0;
            return new ScreenMetricsSnapshot(w, h, s, ox, oy);
        }
        return new ScreenMetricsSnapshot(1920, 1080, 1.0, 0, 0);
    }

    private static MeshRole ParseRole(string? role)
        => string.Equals(role?.Trim(), "Peer", StringComparison.OrdinalIgnoreCase) ? MeshRole.Peer : MeshRole.Master;

    private static ulong MonotonicUs()
        => (ulong)(Stopwatch.GetTimestamp() * 1_000_000L / Stopwatch.Frequency);

    private static async Task SendInputFrameBestEffortAsync(Connection conn, byte[] payload)
    {
        try { await conn.SendFrameAsync(LogicalChannel.Input, payload, MonotonicUs(), CancellationToken.None); }
        catch { }
    }

    private static async Task SendControlBestEffortAsync(Connection conn, string type, object body)
    {
        try { await conn.SendAsync(LogicalChannel.Control, Message.Create(type, body), CancellationToken.None); }
        catch { }
    }

    private static MeshKvmConfig LoadConfig(string path)
    {
        try
        {
            if (File.Exists(path))
                return WireJson.Read<MeshKvmConfig>(File.ReadAllText(path)) ?? new MeshKvmConfig();
        }
        catch { }
        return new MeshKvmConfig();
    }

    private void SaveConfig()
    {
        try
        {
            string tmp = configPath + ".tmp";
            File.WriteAllText(tmp, WireJson.String(config));
            File.Move(tmp, configPath, overwrite: true);
        }
        catch { }
    }

    private static List<MeshMasterProfile> LoadMasters(string path)
    {
        try
        {
            if (File.Exists(path))
                return [.. (WireJson.Read<MeshMasterProfile[]>(File.ReadAllText(path)) ?? [])];
        }
        catch { }
        return [];
    }

    private void SaveMasters()
    {
        try
        {
            string tmp = mastersPath + ".tmp";
            File.WriteAllText(tmp, WireJson.String(savedMasters.ToArray()));
            LanCertificateStore.RestrictToOwner(tmp);
            File.Move(tmp, mastersPath, overwrite: true);
            LanCertificateStore.RestrictToOwner(mastersPath);
        }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        ReleaseKvmControl();
        StopPeerClientLoop();
        if (peerClientTask is not null)
        {
            try { await peerClientTask; } catch { }
        }
        foreach (var inc in incomingOffers.Values)
        {
            try { inc.Cts.Cancel(); inc.Cts.Dispose(); } catch { }
        }
        incomingOffers.Clear();

        if (OperatingSystem.IsWindows())
        {
            StopPeerSourceCapture();
            peerAudioRenderer?.Dispose();
            clipboardWatcher?.Dispose();
            kvmBackend?.Dispose();
            fileDragBackend?.Dispose();
        }
        Clipboard.Dispose();
        if (mdnsBrowser is not null) await mdnsBrowser.DisposeAsync();
        if (bulkServer is not null) await bulkServer.DisposeAsync();
    }
}
