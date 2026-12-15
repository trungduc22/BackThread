using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using BackThread.Audio;
using BackThread.Events;
using BackThread.Host.Companion;
using BackThread.Host.Cron;
using BackThread.Host.Mesh;
using BackThread.Host.StreamDeck;
using BackThread.Media;
using BackThread.Transport;
using BackThread.Worker;

namespace BackThread.Host;

public sealed record ClientViewportState(string Tab = "now", bool Awake = true, bool ScreenDimmed = false);

public sealed partial class HostRuntime : IDisposable
{
    private readonly HostConfig config;
    private readonly string appDataRoot;
    private readonly byte[] key;
    private readonly MediaSessions media = new();
    private readonly EventRouter events = new();
    private readonly NotificationPreviewBuffer notificationPreviews = new();
    private readonly NotificationCollector collector = new();
    private readonly IMultimediaAudioController endpointAudio;
    private readonly VolumeSyncCoordinator volumeSync = new();
    private readonly string audioSyncConfigPath;
    private readonly string audioModeConfigPath;
    private int syncBeepActive;
    private int surroundSweepActive;
    private WasapiPcmRenderer? localSurroundRenderer;
    public AudioSyncCoordinator AudioSync { get; }
    public SurroundAudioCoordinator Surround { get; }
    public StreamDeckService StreamDeck { get; }
    public Action<string>? OnOpenDashboardPageRequested { get; set; }
    private readonly ISystemTelemetryProvider telemetryProvider;
    private readonly IPerAppAudioMixer audioMixer;
    private readonly IGpuMonitor gpuMonitor;
    private readonly ProcessMonitorService processMonitor;
    private readonly SemaphoreSlim actions = new(1, 1);
    private readonly SemaphoreSlim bufferedRequests = new(4, 4);
    private readonly SemaphoreSlim audioControlGate = new(1, 1);
    private readonly SemaphoreSlim mediaChangedSignal = new(0, 1);
    private readonly object stateGate = new();

    private readonly PeerSessions peers;
    private readonly Lock routeGate = new();
    private PeerSession? publishedRoute;
    private Connection? connection => peers.Selected?.Connection;
    private LoopbackBridge? audio => peers.Selected?.Bridge;
    private string state = "starting", lastError = "", audioError = "";
    private bool lastLivePcmDesired = true;
    private AudioOutputMode audioOutputMode;
    private float phoneAppGain;
    private float phonePlayerVolume = 1f;
    private string preferredVolumeLayer = "auto";
    private PowerProfile powerProfile;
    private SystemTelemetrySnapshot? latestTelemetry;

    private X509Certificate2? lanCert;
    private LanTlsServer? lanServer;
    private MdnsAdvertiser? mdns;
    private Channel<Func<Task>>? commandQueue;

    public MediaRouter Router { get; }
    public YtDlpStreamResolver StreamResolver { get; }
    public SpotifyProvider Spotify { get; }
    public HostConfig Config => config;
    public BackThreadSensePod Senses { get; }
    public BackThreadGesturePod Gestures { get; }
    public DeviceRegistry Devices { get; }
    public ActiveRouteManager ActiveRoute { get; } = new();
    public QrPairingService Pairing { get; } = new();
    public OffloadCoordinator Offload { get; } = new();
    public AutomationRuleEngine Rules { get; } = new();
    public ChargeGuardService ChargeGuard { get; }
    public DevSessionMonitor DevMonitor { get; }
    public OmniPushProvisioningService OmniPush { get; }
    public MeshCoordinator Mesh { get; }
    public CompanionSurfaceCoordinator Companion { get; }
    public CronScheduleService Cron { get; }

    public PowerProfile PowerProfile
    {
        get { lock (stateGate) return powerProfile; }
    }

    public HostRuntime(
        HostConfig config,
        ISpotifyTokenStore? spotifyTokens = null,
        HttpMessageHandler? httpHandler = null,
        IMediaUrlProber? urlProber = null,
        IMultimediaAudioController? audioController = null,
        ISystemTelemetryProvider? telemetryProvider = null,
        IPerAppAudioMixer? audioMixer = null,
        IGpuMonitor? gpuMonitor = null,
        ProcessMonitorService? processMonitor = null,
        DeviceRegistry? deviceRegistry = null,
        string? dataDirectory = null,
        IOmniPushSecretStore? omniPushSecrets = null,
        bool allowLoopbackOmniPushForTests = false)
    {
        this.config = config;
        Senses = new(config);
        Gestures = new(config);
        if (config.MaxPeerSessions is < 1 or > 8)
            throw new InvalidDataException("maxPeerSessions must be between 1 and 8.");
        peers = new PeerSessions(config.MaxPeerSessions, TimeSpan.FromSeconds(45));
        this.endpointAudio = audioController ?? new WindowsEndpointAudio();
        this.telemetryProvider = telemetryProvider ?? new SystemTelemetryProvider();
        this.audioMixer = audioMixer ?? new WindowsPerAppAudioMixer();
        this.gpuMonitor = gpuMonitor ?? new WindowsGpuMonitor();
        this.processMonitor = processMonitor ?? new ProcessMonitorService();
        this.ChargeGuard = new ChargeGuardService(httpHandler);
        this.DevMonitor = new DevSessionMonitor(httpHandler);
        this.audioOutputMode = config.AudioOutputMode;
        this.phoneAppGain = config.AudioGain;
        this.powerProfile = config.PowerProfile;
        key = Authentication.LoadKey(config.KeyFile);
        events.HideSensitive = config.HideSensitive;

        appDataRoot = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BackThread");
        OmniPush = new OmniPushProvisioningService(
            config.OmniPush,
            Path.Combine(appDataRoot, "omnipush.json"),
            omniPushSecrets,
            httpHandler,
            allowLoopbackOmniPushForTests,
            enableBuiltInByDefault: config.Transport != "localhost" && httpHandler is null && config.OmniPush.ServerUrls.Length == 0);
        OmniPush.Log += msg => Log?.Invoke(msg);
        Mesh = new MeshCoordinator(
            appDataRoot,
            key,
            config.MaxPeerSessions,
            enableOsHooks: !string.Equals(config.Transport, "localhost", StringComparison.OrdinalIgnoreCase));
        Mesh.Log += msg => Log?.Invoke(msg);
        Companion = new CompanionSurfaceCoordinator(
            appDataRoot,
            enableOsHooks: !string.Equals(config.Transport, "localhost", StringComparison.OrdinalIgnoreCase));
        Companion.Log += msg => Log?.Invoke(msg);
        Companion.GetClipboardHistory = () => Mesh.Clipboard.GetStatusSnapshot().History;
        Companion.PasteClipboardItemAsync = id => Mesh.Clipboard.PasteHistoryItemAsync(id, rebroadcast: true);
        Companion.SavePhotoToClipboardAndDropAsync = (name, bytes) =>
            Mesh.Clipboard.ApplyReceivedImageBytesAsync("companion-camera", "Continuity Camera", name, bytes);
        Companion.SendSurfaceToPeerAsync = async (targetDeviceId, doc, token) =>
        {
            foreach (var p in peers.ReadyPeers())
            {
                if (string.Equals(p.DeviceId, targetDeviceId, StringComparison.OrdinalIgnoreCase))
                    await SendIfConnectedAsync(p, LogicalChannel.Control, Message.Create("companion.surface.update", doc), token).ConfigureAwait(false);
            }
        };
        Companion.SendPortalFrameToPeerAsync = async (targetDeviceId, packet, token) =>
        {
            ulong tsUs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000UL;
            foreach (var p in peers.ReadyPeers())
            {
                if (string.Equals(p.DeviceId, targetDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    try { await p.Connection.SendFrameAsync(LogicalChannel.Media, packet, tsUs, token).ConfigureAwait(false); }
                    catch { }
                }
            }
        };
        Companion.SendCameraRequestToPeerAsync = async (targetDeviceId, token) =>
        {
            foreach (var p in peers.ReadyPeers())
            {
                if (string.Equals(p.DeviceId, targetDeviceId, StringComparison.OrdinalIgnoreCase))
                    await SendIfConnectedAsync(p, LogicalChannel.Control, Message.Create("companion.camera.request", WireJson.Object(("reason", "continuity"))), token).ConfigureAwait(false);
            }
        };
        Companion.TriggerDeckAction = ExecuteCompanionDeckAction;

        Cron = new CronScheduleService(appDataRoot);
        Cron.Log += msg => Log?.Invoke(msg);
        Cron.SendPeerRequestAsync = async (msgType, body, token) =>
        {
            PeerSession? target = (peers.Selected is { Ready: true } sel ? sel : null) ?? peers.ReadyPeers().FirstOrDefault();
            if (target is null)
                return null;
            var reply = await target.Connection.RequestAsync(
                LogicalChannel.Control,
                msgType,
                body,
                token,
                TimeSpan.FromSeconds(35)).ConfigureAwait(false);
            if (string.Equals(reply.Type, "error", StringComparison.Ordinal))
            {
                string err = reply.Body.TryGetProperty("error", out var eEl) ? eEl.GetString() ?? "Peer rejected request" : "Peer rejected request";
                throw new InvalidDataException(err);
            }
            return reply.Body.Clone();
        };

        string defaultRegistryName = string.Equals(config.Transport, "localhost", StringComparison.OrdinalIgnoreCase)
            ? "devices-simulator.json"
            : "devices.json";
        string registryPath = config.Lan.DeviceRegistryPath ?? Path.Combine(appDataRoot, defaultRegistryName);
        Devices = deviceRegistry ?? new DeviceRegistry(registryPath);
        audioSyncConfigPath = Path.Combine(appDataRoot, "audio-sync.json");
        audioModeConfigPath = Path.Combine(appDataRoot, "audio-mode.json");
        if (LoadPersistedAudioMode(audioModeConfigPath) is { } savedMode)
        {
            this.audioOutputMode = savedMode;
            this.config.AudioOutputMode = savedMode;
        }
        AudioSync = new AudioSyncCoordinator(LoadAudioSyncConfig(audioSyncConfigPath));
        Surround = new SurroundAudioCoordinator(Path.Combine(appDataRoot, "surround-audio.json"));
        Surround.RegisterOrUpdateSpeaker(
            SurroundAudioCoordinator.LocalSpeakerId,
            endpointAudio.GetState().DeviceName ?? Environment.MachineName,
            "windows",
            "PC",
            isLocalPc: true,
            canBeAudioSource: true,
            online: true);
        StreamDeck = new StreamDeckService(Path.Combine(appDataRoot, "stream-deck.json"));
        StreamDeck.ConfigChanged += cfg => { _ = PushDeckSnapshotToPhoneAsync(); };

        string defaultTokenPath = config.SpotifyTokenPath ?? Path.Combine(appDataRoot, "spotify-token.dat");

        Spotify = new SpotifyProvider(spotifyTokens ?? new LocalSpotifyTokenStore(defaultTokenPath), httpHandler, config.SpotifyClientId);
        var youtube = new YouTubeProvider(httpHandler);
        IMediaUrlProber? prober = urlProber;
        if (prober is null && (httpHandler != null || !string.Equals(config.Transport, "localhost", StringComparison.OrdinalIgnoreCase)))
        {
            prober = new HttpMediaUrlProber(httpHandler);
        }
        StreamResolver = new YtDlpStreamResolver(appDataRoot);
        Router = new MediaRouter(new DirectMediaProvider(prober), youtube, prober, config.DeviceHasInternet, config.AllowExperimentalYouTubeEmbed, StreamResolver)
        {
            PauseWindowsMediaAsync = PauseWindowsSourceAsync,
            ResumeWindowsMediaAsync = ResumeWindowsSourceAsync,
            WindowsCommandAsync = ExecuteWindowsMediaCommandAsync
        };
        Router.SetAudioOutputMode(this.audioOutputMode);
        lastLivePcmDesired = Router.ShouldStreamLivePcm;
        Router.StateChanged += s =>
        {
            MediaStateChanged?.Invoke(s);
            if (s.ShouldStreamLivePcm != Volatile.Read(ref lastLivePcmDesired))
            {
                Volatile.Write(ref lastLivePcmDesired, s.ShouldStreamLivePcm);
                SignalAudioPolicyChange();
            }
        };
        media.Changed += SignalMediaChanged;
        var initialEp = endpointAudio.GetState();
        volumeSync.SeedStartup(initialEp.Available ? initialEp.VolumeScalar : config.AudioGain, initialEp.Muted);
        endpointAudio.EndpointVolumeChanged += OnWindowsEndpointVolumeChanged;
        endpointAudio.StartObserving();
    }

    private void OnWindowsEndpointVolumeChanged(object? sender, EndpointVolumeSnapshot snap)
    {
        AudioOutputMode mode;
        lock (stateGate) mode = audioOutputMode;
        bool effectiveMuted = mode == AudioOutputMode.PhoneOnly ? false : snap.Muted;
        var decision = volumeSync.ProcessUpdate(VolumeUpdateOrigin.Windows, snap.VolumeScalar, effectiveMuted);
        if (!decision.Accepted)
            return;

        AudioControlChanged?.Invoke(CurrentAudioControlState());
        if (!decision.ShouldPropagateToPeer || mode == AudioOutputMode.PcOnly)
            return;

        var conn = connection;
        if (conn is null)
            return;

        float targetGain = decision.Muted ? 0f : decision.VolumeScalar;
        lock (stateGate) phoneAppGain = targetGain;

        DispatchBounded(async () =>
        {
            try
            {
                await conn.RequestAsync(LogicalChannel.Control, "audio.volume", global::BackThread.Transport.WireJson.Object(
                    ("value", targetGain),
                    ("muted", decision.Muted),
                    ("revision", decision.Revision),
                    ("origin", "pc")), CancellationToken.None).ConfigureAwait(false);
                await PushAudioControlStateAsync(conn, CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
        });
    }

    public event Action<string>? Log;
    public event Action<JobState>? JobProgress;
    public event Action<MediaSessionState>? MediaStateChanged;
    public event Action<AudioControlState>? AudioControlChanged;

    public SystemTelemetrySnapshot LatestTelemetry
    {
        get { lock (stateGate) return latestTelemetry ?? new(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null, null, null, null, null, null, "Unavailable", null, null, "Unavailable", 0, null, false, Environment.OSVersion.Platform.ToString()); }
    }

    public PairedDeviceRecord? ActiveDevice
    {
        get
        {
            string? id = ActiveRoute.Snapshot.ActiveDeviceId;
            return id is not null ? Devices.Get(id) : null;
        }
    }

    public object LanStatus
    {
        get
        {
            var route = ActiveRoute.Snapshot;
            return global::BackThread.Transport.WireJson.Object(
                ("enabled", lanServer is not null),
                ("configuredEnabled", config.Lan.Enabled || config.Transport == "wifi"),
                ("port", lanServer?.Port ?? config.Lan.Port),
                ("pcId", lanServer?.PcId),
                ("fingerprint", lanServer?.Fingerprint),
                ("checkCode", lanServer?.HumanCheckCode),
                ("mdnsActive", mdns is not null),
                ("hosts", LanNetworkDiscovery.GetReachableAddresses()),
                ("activeRoute", route.Route.ToString()),
                ("remoteAddress", route.RemoteAddress),
                ("rttMilliseconds", route.RttMilliseconds),
                ("failoverCount", route.FailoverCount),
                ("audioPacketMs", route.AudioProfile.PacketMs),
                ("pairedDevicesCount", Devices.List().Count(d => !d.Revoked)));
        }
    }

    public object Status
    {
        get
        {
            var m = Router.CurrentState;
            var ac = CurrentAudioControlState();
            var tel = LatestTelemetry;
            var route = ActiveRoute.Snapshot;
            var activeDev = ActiveDevice;
            var offloadSnap = Offload.Snapshot(config.Offload, PowerProfile, activeDev);
            lock (stateGate)
                return global::BackThread.Transport.WireJson.Object(
                    ("state", state),
                    ("lastError", lastError),
                    ("audioError", audioError),
                    ("transport", config.Transport),
                    ("activeRoute", route.Route.ToString()),
                    ("remoteAddress", route.RemoteAddress),
                    ("rttMilliseconds", route.RttMilliseconds),
                    ("failoverCount", route.FailoverCount),
                    ("audioPacketMs", audio?.ActivePacketMs ?? route.AudioProfile.PacketMs),
                    ("audioSilenceSleep", audio?.IsInSilenceSleep ?? false),
                    ("powerProfile", powerProfile.ToString()),
                    ("viewportTab", peers.Selected?.Viewport.Tab ?? "now"),
                    ("lanEnabled", lanServer is not null),
                    ("lanPort", lanServer?.Port ?? config.Lan.Port),
                    ("lanCheckCode", lanServer?.HumanCheckCode),
                    ("simulated", config.Transport == "localhost"),
                    ("device", audio?.DeviceName ?? ac.DeviceName),
                    ("activeDevice", activeDev),
                    ("captureError", audio?.LastError),
                    ("captureSignalStatus", ac.CaptureSignalStatus),
                    ("audioOutputMode", ac.Mode.ToString()),
                    ("pcVolumeScalar", ac.PcVolumeScalar),
                    ("pcMuted", ac.PcMuted),
                    ("phoneAppGain", ac.PhoneAppGain),
                    ("phonePlayerVolume", ac.PhonePlayerVolume),
                    ("audioFrames", audio?.FramesSent ?? 0),
                    ("captureBufferedBytes", audio?.Ring.Count ?? 0),
                    ("captureDroppedBytes", audio?.Ring.DroppedBytes ?? 0),
                    ("captureSilenceBytes", audio?.Ring.SilenceBytes ?? 0),
                    ("audioDroppedFrames", connection?.DroppedAudio ?? 0),
                    ("audioWriteMaximumMilliseconds", connection?.AudioWriteMaximumMilliseconds ?? 0),
                    ("audioSlowWrites", connection?.AudioSlowWrites ?? 0),
                    ("audioQueueMaximumMilliseconds", connection?.AudioQueueMaximumMilliseconds ?? 0),
                    ("audioQueueResidenceMaximumMilliseconds", connection?.AudioQueueResidenceMaximumMilliseconds ?? 0),
                    ("audioPacingMaximumLatenessMilliseconds", audio?.PacingMaximumLatenessMilliseconds ?? 0),
                    ("audioPacingLateFrames", audio?.PacingLateFrames ?? 0),
                    ("audioPacingResets", audio?.PacingResets ?? 0),
                    ("deviceHasInternet", config.DeviceHasInternet),
                    ("mediaOwner", m.Owner.ToString()),
                    ("playbackMode", m.Mode.ToString()),
                    ("handoffStage", m.Stage.ToString()),
                    ("shouldStreamLivePcm", m.ShouldStreamLivePcm),
                    ("spotifyConnected", Spotify.IsAuthenticated),
                    ("notificationAccess", NotificationAccessStatus()),
                    ("offload", offloadSnap),
                    ("rulesActive", Rules.ActiveRuleIds),
                    ("rulesPausedUntilUnixMs", Rules.PausedUntilUnixMs),
                    ("chargeGuard", ChargeGuard.GetStatus(config.ChargeGuard)),
                    ("telemetry", tel));
        }
    }

    private void SetState(string value, string error = "")
    {
        lock (stateGate) { state = value; lastError = error; }
        Log?.Invoke(value + (error.Length == 0 ? "" : ": " + error));
    }
    public RemoteWorker Worker => peers.Selected?.Worker ?? throw new IOException("Agent is not connected");

    public PowerProfile SetPowerProfile(PowerProfile profile)
    {
        if (!Enum.IsDefined(profile)) throw new InvalidDataException("Invalid power profile");
        lock (stateGate) powerProfile = profile;
        Log?.Invoke("Power profile changed to " + profile);
        return profile;
    }

    public PairingSessionSnapshot StartQrPairing()
    {
        EnsureLanServerStarted();
        OmniPush.EnsureStartedIfEnabled();
        var server = lanServer ?? throw new InvalidOperationException("Wi-Fi TLS listener is not enabled");
        var hosts = LanNetworkDiscovery.GetReachableAddresses();
        return Pairing.CreateSession(Environment.MachineName, server.Fingerprint, server.Port, hosts);
    }

    public IReadOnlyList<PairedDeviceRecord> ListDevices() => Devices.List();
    public bool RevokeDevice(string deviceId)
    {
        bool ok = Devices.Revoke(deviceId);
        DisconnectDevice(deviceId);
        _ = RevokeOmniPushSafelyAsync(deviceId, CancellationToken.None);
        return ok;
    }

    public async Task<bool> RevokeDeviceAsync(string deviceId, CancellationToken ct)
    {
        bool ok = Devices.Revoke(deviceId);
        DisconnectDevice(deviceId);
        await RevokeOmniPushSafelyAsync(deviceId, ct).ConfigureAwait(false);
        return ok;
    }

    public bool RemoveDevice(string deviceId)
    {
        bool ok = Devices.Remove(deviceId, preserveRevocationTombstone: true);
        DisconnectDevice(deviceId);
        _ = RevokeOmniPushSafelyAsync(deviceId, CancellationToken.None);
        return ok;
    }

    public async Task<bool> RemoveDeviceAsync(string deviceId, CancellationToken ct)
    {
        bool ok = Devices.Remove(deviceId, preserveRevocationTombstone: true);
        DisconnectDevice(deviceId);
        await RevokeOmniPushSafelyAsync(deviceId, ct).ConfigureAwait(false);
        return ok;
    }

    private async Task RevokeOmniPushSafelyAsync(string deviceId, CancellationToken ct)
    {
        try { await OmniPush.RevokeReceiverAsync(deviceId, ct).ConfigureAwait(false); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { Log?.Invoke("OmniPush revoke warning: " + ex.Message); }
    }

    public Task<bool> ToggleMuteAsync(CancellationToken ct)
    {
        var ep = endpointAudio.GetState();
        bool next = !ep.Muted;
        endpointAudio.SetMuted(next);
        return Task.FromResult(next);
    }

    private void DisconnectDevice(string deviceId) => peers.CancelDevice(deviceId);

    public PeerSnapshot[] ListPeers() => peers.ReadyPeers().Select(peers.Snapshot).ToArray();

    public PeerSnapshot SelectPeer(PeerTarget target)
    {
        var peer = peers.Select(target);
        SyncSelectedRoute();
        return peers.Snapshot(peer);
    }

    public PeerLeaseStatus GetPeerLeaseStatus(PeerTarget target) => peers.LeaseStatus(target);

    public async Task<PeerSnapshot> SetPeerMixerAsync(PeerTarget target, float? gain, bool? muted, CancellationToken ct)
    {
        if (gain is float value && (!float.IsFinite(value) || value is < 0 or > 1.5f))
            throw new InvalidDataException("Gain must be between 0 and 1.5.");
        var peer = peers.Require(target, PeerSessions.Audio);
        await peer.MixerWrites.WaitAsync(ct);
        try
        {
            peers.Require(target, PeerSessions.Audio);
            var previous = peer.Mixer;
            var updated = previous with { Gain = gain ?? previous.Gain, Muted = muted ?? previous.Muted };
            if (peer.SupportsMixer)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, peer.Token);
                await peer.Connection.RequestAsync(LogicalChannel.Control, "peer.audio.state", updated, linked.Token);
            }
            peers.Require(target, PeerSessions.Audio);
            peer.Mixer = updated;
            return peers.Snapshot(peer);
        }
        finally { peer.MixerWrites.Release(); }
    }

    private void SyncSelectedRoute()
    {
        lock (routeGate)
        {
            var selected = peers.Selected;
            if (ReferenceEquals(selected, publishedRoute))
                return;
            if (publishedRoute != null)
                Router.OnTransportDisconnected();
            publishedRoute = selected;
            if (selected is null)
            {
                ActiveRoute.Clear();
                SafeRestorePcMute();
                SetState("disconnected");
            }
            else
            {
                ActiveRoute.SetActive(selected.Route, selected.RemoteAddress, selected.DeviceId);
                SetState("connected");
            }
        }
        SignalAudioPolicyChange();
    }

    public Task PushDeckSnapshotToPhoneAsync(CancellationToken ct = default) =>
        BroadcastAsync(LogicalChannel.Control, Message.Create("deck.snapshot",
            StreamDeck.BuildRemoteSnapshot(deviceConnected: true)), ct);

    private Task BroadcastAsync(LogicalChannel channel, Message message, CancellationToken ct) =>
        Task.WhenAll(peers.ReadyPeers().Select(peer => SendIfConnectedAsync(peer, channel, message, ct)));

    private static async Task SendIfConnectedAsync(PeerSession peer, LogicalChannel channel, Message message, CancellationToken ct)
    {
        try { await peer.Connection.SendAsync(channel, message, ct); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or ChannelClosedException)
        { ct.ThrowIfCancellationRequested(); }
    }

    public IReadOnlyList<PerAppAudioSession> ListPerAppAudio() => audioMixer.ListSessions();
    public PerAppAudioSession? SetPerAppAudio(int processId, float? volumeScalar, bool? muted) => audioMixer.SetSessionVolume(processId, volumeScalar, muted);
    public IReadOnlyList<GpuAdapterSnapshot> SampleGpu() => gpuMonitor.Sample();
    public IReadOnlyList<ProcessSummary> SampleProcesses(int limit = 10) => processMonitor.SampleTop(limit);
    public Task<DevSessionSnapshot> SampleDevSessionsAsync(CancellationToken ct) => DevMonitor.SampleAsync(config.DevMonitor, ct);
    public ChargeGuardStatus GetChargeGuardStatus() => ChargeGuard.GetStatus(config.ChargeGuard);
    public object GetRulesStatus() => global::BackThread.Transport.WireJson.Object(("configured", config.Rules.Length), ("active", Rules.ActiveRuleIds), ("pausedUntilUnixMs", Rules.PausedUntilUnixMs));
    public void PauseRules(int minutes) => Rules.Pause(minutes);
    public Task<FeedProxyResult> FetchSafeFeedAsync(string? url, CancellationToken ct) => SafeFeedProxy.FetchAsync(url, config.FeedProxy, ct);

    public OffloadCoordinatorSnapshot GetOffloadSnapshot() => Offload.Snapshot(config.Offload, PowerProfile, ActiveDevice);

    public OffloadDecision EvaluateOffload(OffloadCandidate candidate)
    {
        var tel = LatestTelemetry;
        var hostLoad = new HostLoadMetrics(
            CpuUsagePercent: tel.CpuUsagePercent ?? 0,
            MemoryUsedPercent: tel.MemoryUsedPercent ?? 0,
            PowerProfile: PowerProfile,
            VideoPlayingOnPc: Router.CurrentState.Owner == PlaybackOwner.WindowsOwned);
        return Offload.Evaluate(candidate, hostLoad, ActiveDevice, ActiveRoute.Snapshot, config.Offload);
    }

    private void SignalAudioPolicyChange()
    {
        foreach (var peer in peers.ReadyPeers())
            peer.WakeAudio();
    }

    private void SignalMediaChanged()
    {
        if (mediaChangedSignal.CurrentCount == 0)
            try { mediaChangedSignal.Release(); } catch (SemaphoreFullException) { }
    }

    public AudioControlState CurrentAudioControlState()
    {
        var ep = endpointAudio.GetState();
        var m = Router.CurrentState;
        AudioOutputMode mode;
        float gain, playerVol;
        string layerPref;
        bool streamActive;
        lock (stateGate)
        {
            mode = audioOutputMode;
            gain = phoneAppGain;
            playerVol = phonePlayerVolume;
            layerPref = preferredVolumeLayer;
            streamActive = connection != null && config.StreamAudio && Router.ShouldStreamLivePcm;
        }
        string activeLayer = ResolveActiveVolumeLayer(layerPref, mode, m.Owner);
        var selectedAudio = audio;
        string capStatus = selectedAudio != null
            ? selectedAudio.GetCaptureSignalStatus(config.FixtureAudio, streamActive, ep.Muted)
            : (streamActive ? (config.FixtureAudio ? "fixture" : "unknown") : "stopped");
        string? warning = mode == AudioOutputMode.PhoneOnly && capStatus == "silent-driver-coupled"
            ? "Windows driver silences loopback capture while PC speaker is muted; switch to Both if phone audio is silent."
            : ep.Error;

        return new AudioControlState(
            Mode: mode,
            PcVolumeScalar: ep.VolumeScalar,
            PcMuted: ep.Muted,
            PcMuteSavedByBackThread: ep.MuteSavedByBackThread,
            PcEndpointAvailable: ep.Available,
            ActiveVolumeLayer: activeLayer,
            PhoneAppGain: gain,
            PhonePlayerVolume: playerVol,
            CaptureSignalStatus: capStatus,
            DeviceName: ep.DeviceName,
            Warning: warning);
    }

    private static string ResolveActiveVolumeLayer(string preferred, AudioOutputMode mode, PlaybackOwner owner)
    {
        if (preferred is "pc" or "app" or "player") return preferred;
        if (owner == PlaybackOwner.iPhoneOwned && mode != AudioOutputMode.PcOnly) return "player";
        if (mode == AudioOutputMode.PcOnly) return "pc";
        if (mode == AudioOutputMode.PhoneOnly) return "app";
        return "pc";
    }

    private void EnsureLanServerStarted()
    {
        if (lanServer is not null) return;
        string certPath = config.Lan.CertificatePath ?? Path.Combine(appDataRoot, "lan-tls.pfx");
        lanCert ??= LanCertificateStore.LoadOrCreate(certPath, Environment.MachineName);

        IPAddress bindIp = IPAddress.TryParse(config.Lan.BindAddress, out var parsed) ? parsed : IPAddress.Any;
        lanServer = new LanTlsServer(lanCert, key, Pairing, config.Lan.Port, bindIp, Environment.MachineName, Devices)
        {
            OmniPushProvisioner = OmniPush.ProvisionReceiverAsync
        };
        lanServer.Log += msg => Log?.Invoke(msg);
        lanServer.Start();

        if (config.Lan.AdvertiseMdns)
        {
            mdns = new MdnsAdvertiser(Environment.MachineName, lanServer.Port, lanServer.PcId, lanServer.Fingerprint);
            mdns.Start();
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        foreach (string source in config.BlockedSources) events.BlockedSources.Add(source);
        try { await media.InitializeAsync(); } catch (Exception ex) { Log?.Invoke("Media unavailable: " + ex.Message); }

        try { OmniPush.EnsureStartedIfEnabled(); }
        catch (Exception ex) { Log?.Invoke("OmniPush built-in relay unavailable: " + ex.Message); }

        bool hasTrustedDevices = Devices.List().Any(d => !d.Revoked);
        if (config.Lan.Enabled || config.Transport is "wifi" or "auto" || hasTrustedDevices)
        {
            try { EnsureLanServerStarted(); }
            catch (Exception ex) { Log?.Invoke("Wi-Fi TLS listener unavailable: " + ex.Message); }
        }
        try
        {
            if (lanCert is null && !string.Equals(config.Transport, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                string certPath = config.Lan.CertificatePath ?? Path.Combine(appDataRoot, "lan-tls.pfx");
                lanCert = LanCertificateStore.LoadOrCreate(certPath, Environment.MachineName);
            }
            IPAddress bindIp = IPAddress.TryParse(config.Lan.BindAddress, out var parsedBind) ? parsedBind : IPAddress.Any;
            int? avoidPort = OmniPush.IsEnabled ? config.OmniPush.BuiltInPort : null;
            Mesh.Start(lanCert, lanServer?.Port ?? config.Lan.Port, avoidPort, bindIp);
            Companion.Start();
        }
        catch (Exception ex) { Log?.Invoke("Mesh coordinator startup warning: " + ex.Message); }

        // Bounded 2-worker command queue replaces unbounded Task.Run dispatch on weak PCs.
        var queue = Channel.CreateBounded<Func<Task>>(new BoundedChannelOptions(32) { FullMode = BoundedChannelFullMode.Wait });
        commandQueue = queue;
        using var running = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var commandWorkers = new[]
        {
            RunCommandWorkerAsync(queue.Reader, running.Token),
            RunCommandWorkerAsync(queue.Reader, running.Token)
        };

#if BACKTHREAD_LEGACY_HTTP
        LocalApi? api = config.EnableHttpApi ? new LocalApi(this, config.ApiPort, key) : null;
        Task apiTask = api is not null ? api.RunAsync(ct) : Task.Delay(Timeout.Infinite, ct);
#else
        Task apiTask = Task.Delay(Timeout.Infinite, ct);
#endif
        var transportTasks = new List<Task>();
        try
        {
            SetState("connecting");
            if (config.Transport == "localhost")
                transportTasks.Add(LocalhostLoopAsync(running.Token));
            else
            {
                if (config.Transport is "usb" or "auto")
                    transportTasks.Add(UsbLoopAsync(running.Token));
                if (config.Transport is "wifi" or "auto" || lanServer is not null)
                    transportTasks.Add(LanLoopAsync(running.Token));
            }
            if (config.CollectWindowsNotifications)
                transportTasks.Add(NotificationLoopAsync(running.Token));
            var completed = await Task.WhenAny(Task.WhenAll(transportTasks), apiTask);
            await completed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            await running.CancelAsync();
            try { await Task.WhenAll(transportTasks); } catch (OperationCanceledException) when (running.IsCancellationRequested) { }
            queue.Writer.TryComplete();
            try { await Task.WhenAll(commandWorkers); } catch (OperationCanceledException) when (running.IsCancellationRequested) { }
            commandQueue = null;
            SafeRestorePcMute();
#if BACKTHREAD_LEGACY_HTTP
            api?.Stop();
#endif
            try { await apiTask; } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            if (mdns is not null) { await mdns.DisposeAsync(); mdns = null; }
            if (lanServer is not null) { await lanServer.DisposeAsync(); lanServer = null; }
            SetState("stopped");
        }
    }

    private async Task LocalhostLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var client = new TcpClient { NoDelay = true };
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                await client.ConnectAsync(IPAddress.Loopback, config.DevicePort, timeout.Token);
                await RunPeerAsync(client.GetStream(), TransportRouteKind.Localhost, "127.0.0.1", "simulator",
                    "BackThread Simulator", false, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                RecordTransportError(ex);
            }
            await Task.Delay(250, ct);
        }
    }

    private async Task UsbLoopAsync(CancellationToken ct)
    {
        var mux = new UsbMux();
        var connections = new Dictionary<string, Task>(StringComparer.OrdinalIgnoreCase);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                foreach (string id in connections.Where(entry => entry.Value.IsCompleted).Select(entry => entry.Key).ToArray())
                {
                    await connections[id];
                    connections.Remove(id);
                }
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(2));
                    var devices = await mux.ListAsync(timeout.Token);
                    foreach (var device in devices.Where(device => config.DeviceSerial is null ||
                        string.Equals(config.DeviceSerial, device.Serial, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (connections.Count >= config.MaxPeerSessions || peers.Count >= config.MaxPeerSessions)
                            break;
                        if (!connections.ContainsKey(device.Serial) && !Devices.IsRevoked(device.Serial))
                            connections.Add(device.Serial, RunUsbPeerAsync(mux, device, ct));
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested) { RecordTransportError(ex); }
                await Task.Delay(1000, ct);
            }
        }
        finally { await Task.WhenAll(connections.Values); }
    }

    private async Task RunUsbPeerAsync(UsbMux mux, UsbDevice device, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            using var stream = await mux.ConnectAsync(device.Id, config.DevicePort, timeout.Token);
            await RunPeerAsync(stream, TransportRouteKind.Usb, device.Serial, device.Serial, "iPhone", false, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { RecordTransportError(ex); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task LanLoopAsync(CancellationToken ct)
    {
        var connections = new List<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (lanServer is null)
                {
                    try { EnsureLanServerStarted(); }
                    catch (Exception ex)
                    {
                        RecordTransportError(ex);
                        await Task.Delay(2000, ct);
                        continue;
                    }
                }
                var incoming = await lanServer!.Sessions.ReadAsync(ct);
                connections.RemoveAll(task => task.IsCompletedSuccessfully);
                if (connections.Count >= config.MaxPeerSessions || peers.Count >= config.MaxPeerSessions)
                    await incoming.DisposeAsync();
                else
                    connections.Add(RunLanPeerAsync(incoming, ct));
            }
        }
        finally { await Task.WhenAll(connections); }
    }

    private async Task RunLanPeerAsync(IncomingTlsSession incoming, CancellationToken ct)
    {
        await using (incoming)
            await RunPeerAsync(incoming.Stream, incoming.RouteKind, incoming.RemoteAddress,
                incoming.DeviceId ?? "wifi-" + incoming.RemoteAddress, incoming.DeviceName ?? "iPhone", true, ct);
    }

    private void RecordTransportError(Exception error)
    {
        if (peers.Selected is null)
            SetState("disconnected", error.Message);
        Log?.Invoke("Peer transport: " + error.Message);
    }

    internal async Task RunPeerAsync(Stream stream, TransportRouteKind route, string remote,
        string deviceId, string deviceName, bool authenticated, CancellationToken ct, string? pcId = null)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            if (!authenticated)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                await Authentication.ClientAsync(stream, key, timeout.Token);
            }
            if (Devices.IsRevoked(deviceId))
                return;

            await using var conn = new Connection(stream);
            using var peer = peers.Admit(deviceId, pcId ?? lanServer?.PcId ?? Environment.MachineName, route, remote, conn, lifetime);
            if (peer is null)
                return;
            var tasks = new List<Task>();
            try
            {
                // Recheck after registration, closing the race with a local unpair or revoke.
                if (Devices.IsRevoked(deviceId))
                    return;
                tasks.Add(conn.RunAsync((frame, message, token) => ReceiveAsync(peer, frame, message, token), peer.Token));
                var hello = await conn.RequestAsync(LogicalChannel.Control, "hello", WireJson.Object(
                    ("host", "BackThread.Host"), ("protocol", 2), ("route", route.ToString()),
                    ("peerId", peer.Id), ("pcId", peer.PcId), ("generation", peer.Generation),
                    ("deviceKind", "windows"), ("role", Mesh.CurrentRole.ToString()),
                    ("bulkPort", Mesh.BulkPort), ("fingerprint", lanServer?.Fingerprint),
                    ("screenMetrics", Mesh.GetLocalScreenMetrics()),
                    ("capabilities", new[] { "hybrid-media", "buffered-media", "top-bar-notifications", "telemetry",
                        "audio-modes", "sync", "wifi-tls", "adaptive-audio", "per-app-mixer", "gpu-monitor", "offload-v2",
                        "rules", "multi-pc-v1", "peer-mixer-v1", "mesh-peer-v1", "kvm-v1", "file-drag-v1",
                        "audio-receiver-v1", "surround-v1", "clipboard-v1", "companion-v1", "portal-v1" })), peer.Token, TimeSpan.FromSeconds(8));

                peer.SetCapabilities(hello.Body);
                Mesh.RegisterPeerFromHello(peer.Id, deviceName, remote, conn, hello.Body);
                Companion.RegisterOrUpdatePeer(peer.DeviceId, deviceName, peer.SupportsCompanion, peer.SupportsPortal);
                _ = DrainCronAlertsForPeerAsync(peer.DeviceId, deviceName, peer.Token);
                Surround.RegisterOrUpdateSpeaker(
                    peer.DeviceId,
                    deviceName,
                    peer.DeviceKind,
                    peer.Route == TransportRouteKind.Usb ? "USB" : "Wi-Fi",
                    isLocalPc: false,
                    canBeAudioSource: peer.DeviceKind is "windows" or "macos",
                    online: true);
                if (peer.SupportsMixer && hello.Body.TryGetProperty("peerCount", out var count) && count.TryGetInt32(out var reported))
                    peer.SetPeerCount(reported);
                Devices.UpdateFromHello(deviceId, deviceName, route, hello.Body);
                await conn.RequestAsync(LogicalChannel.Control, "action.registry", WireJson.Object(("actions",
                    config.Actions.Select(action => WireJson.Object(("Id", action.Id), ("Title", action.Title))))),
                    peer.Token, TimeSpan.FromSeconds(5));

                if (route == TransportRouteKind.Usb && lanServer is { } server && config.Lan.AutoProvisionOverUsb)
                {
                    OmniPushProvisionBundle? omniBundle = null;
                    if (OmniPush.IsEnabled)
                    {
                        try
                        {
                            using var omniTimeout = CancellationTokenSource.CreateLinkedTokenSource(peer.Token);
                            omniTimeout.CancelAfter(TimeSpan.FromSeconds(6));
                            var omniResult = await OmniPush.ProvisionReceiverAsync(deviceId, deviceName, omniTimeout.Token);
                            omniBundle = omniResult.Bundle;
                        }
                        catch (Exception ex) when (!peer.Token.IsCancellationRequested)
                        {
                            Log?.Invoke("OmniPush USB provisioning skipped: " + ex.Message);
                        }
                    }
                    var provision = QrPairingService.BuildUsbProvisionPayload(Environment.MachineName, server.Fingerprint,
                        server.Port, LanNetworkDiscovery.GetReachableAddresses(), key, omniBundle);
                    await conn.SendAsync(LogicalChannel.Control, Message.Create("transport.wifi.provision", provision), peer.Token);
                }

                if (!peers.Renew(peer))
                    return;
                peers.MarkReady(peer);
                SyncSelectedRoute();

                bool isDesktopMeshOnly = peer.SupportsMeshPeer && !peer.SupportsMixer && peer.DeviceKind is "windows" or "macos";
                if (!isDesktopMeshOnly)
                {
                    SignalAudioPolicyChange();
                    RegisterPeerInAudioSync(peer);
                    await SendIfConnectedAsync(peer, LogicalChannel.Control,
                        Message.Create("deck.snapshot", StreamDeck.BuildRemoteSnapshot(deviceConnected: true)), peer.Token);
                    if (ReferenceEquals(peers.Selected, peer))
                    {
                        lock (stateGate) audioError = "";
                        await ReconcileOnConnectAsync(conn, hello.Body, peer.Token);
                        await ApplyConfiguredOutputModeOnConnectAsync(conn, peer.Token);
                    }
                    else
                    {
                        await PushAudioControlStateAsync(conn, peer.Token);
                    }
                    await PushAudioSyncConfigToPeerAsync(peer, GetAudioSyncSnapshot(), peer.Token);
                    if (peer.SupportsSurround)
                        await PushSurroundConfigToPeerAsync(peer, Surround.IsEnabled, peer.Token);

                    tasks.Add(HeartbeatAsync(peer, peer.Token));
                    tasks.Add(AudioSyncProbeLoopAsync(peer, peer.Token));
                    tasks.Add(MediaLoopAsync(conn, peer.Token));
                    tasks.Add(TelemetryLoopAsync(peer, peer.Token));
                    tasks.Add(AudioLoopAsync(peer, peer.Token));
                }
                else
                {
                    if (peer.SupportsAudioReceiver)
                    {
                        RegisterPeerInAudioSync(peer);
                        await PushAudioSyncConfigToPeerAsync(peer, GetAudioSyncSnapshot(), peer.Token);
                        if (peer.SupportsSurround)
                            await PushSurroundConfigToPeerAsync(peer, Surround.IsEnabled, peer.Token);
                        await PushAudioSourceSelectToPeerAsync(peer, peer.Token);
                        tasks.Add(AudioSyncProbeLoopAsync(peer, peer.Token));
                        tasks.Add(AudioLoopAsync(peer, peer.Token));
                    }
                    tasks.Add(HeartbeatAsync(peer, peer.Token));
                }
                await await Task.WhenAny(tasks);
            }
            finally
            {
                await lifetime.CancelAsync();
                Mesh.UnregisterPeer(peer.Id);
                peers.Remove(peer);
                if (!peers.ReadyPeers().Any(p => string.Equals(p.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)))
                {
                    AudioSync.RemoveDevice(deviceId);
                    Surround.RemoveSpeaker(deviceId);
                    Companion.RemovePeer(deviceId);
                    UpdateLocalSurroundRendererState();
                    WakeAudioPeersForSurroundChange();
                }
                SyncSelectedRoute();
                SignalAudioPolicyChange();
                try { await Task.WhenAll(tasks); }
                catch (Exception) when (lifetime.IsCancellationRequested) { }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { RecordTransportError(ex); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task RunCommandWorkerAsync(ChannelReader<Func<Task>> reader, CancellationToken ct)
    {
        try
        {
            await foreach (var work in reader.ReadAllAsync(ct))
            {
                try { await work(); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) { Log?.Invoke("Command dispatch error: " + ex.Message); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void DispatchBounded(Func<Task> work)
    {
        var q = commandQueue;
        if (q is not null && q.Writer.TryWrite(work)) return;
        _ = Task.Run(work, CancellationToken.None);
    }

    private void SafeRestorePcMute()
    {
        try { endpointAudio.RestoreMuteIfSaved(); } catch { }
    }

    private async Task ApplyConfiguredOutputModeOnConnectAsync(Connection c, CancellationToken ct)
    {
        AudioOutputMode currentMode;
        lock (stateGate) currentMode = audioOutputMode;
        if (currentMode == AudioOutputMode.PhoneOnly)
            endpointAudio.EnsureMutedForPhoneOnly();
        else
            endpointAudio.RestoreMuteIfSaved();
        Router.SetAudioOutputMode(currentMode);
        await PushAudioControlStateAsync(c, ct);
    }

    private async Task PushAudioControlStateAsync(Connection? c, CancellationToken ct)
    {
        var ac = CurrentAudioControlState();
        AudioControlChanged?.Invoke(ac);
        if (c != null)
        {
            try { await c.SendAsync(LogicalChannel.Control, Message.Create("audio.control.state", ac), ct); }
            catch { }
        }
    }

    private async Task ReconcileOnConnectAsync(Connection c, JsonElement helloBody, CancellationToken ct)
    {
        bool supportsSync = false;
        if (helloBody.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array)
            supportsSync = caps.EnumerateArray().Any(x => x.GetString() is "hybrid-media" or "sync");
        if (!supportsSync) return;
        try
        {
            var syncReply = await c.RequestAsync(LogicalChannel.Media, "media.sync", Router.BuildHostSyncPayload(), ct, TimeSpan.FromSeconds(5));
            var agentSync = WireJson.Read<AgentMediaSync>(syncReply.Body);
            if (agentSync != null)
            {
                var synced = Router.ApplyAgentSync(agentSync);
                if (synced.Owner == PlaybackOwner.iPhoneOwned && config.PauseWindowsOnConfirmedHandoff)
                {
                    try { await PauseWindowsSourceAsync(synced.WindowsSource); }
                    catch { }
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log?.Invoke("Media sync unavailable: " + ex.Message);
        }
    }

    private bool ShouldAudioLoopStream(PeerSession peer, out bool externalPcmFeed)
    {
        bool isDesktopMesh = peer.SupportsMeshPeer && !peer.SupportsMixer && peer.DeviceKind is "windows" or "macos";
        bool surroundOn = Surround.IsEnabled;
        bool sourceIsRemote = surroundOn && !string.Equals(Surround.ActiveAudioSourceNodeId, SurroundAudioCoordinator.LocalSourceId, StringComparison.OrdinalIgnoreCase);
        bool isCurrentRemoteSource = sourceIsRemote && string.Equals(peer.DeviceId, Surround.ActiveAudioSourceNodeId, StringComparison.OrdinalIgnoreCase);
        externalPcmFeed = sourceIsRemote;

        if (isCurrentRemoteSource)
            return false;
        if (isDesktopMesh)
            return surroundOn && peer.SupportsAudioReceiver;
        return config.StreamAudio && (Router.ShouldStreamLivePcm || surroundOn);
    }

    private async Task AudioLoopAsync(PeerSession peer, CancellationToken ct)
    {
        var conn = peer.Connection;
        while (!ct.IsCancellationRequested)
        {
            if (!ShouldAudioLoopStream(peer, out bool externalPcmFeed))
            {
                await peer.AudioChanged.WaitAsync(ct);
                continue;
            }
            int packetMs = peers.PacketMs(peer);
            var profile = AdaptiveAudioProfile.ForRoute(peer.Route) with { PacketMs = packetMs, BytesPerPacket = packetMs * 192 };
            using var slice = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task? streaming = null;
            using var soundBubble = OperatingSystem.IsWindows() && !config.FixtureAudio && !externalPcmFeed ? SoundBubble.TryOpen(config, Log) : null;
            try
            {
                float gain;
                lock (stateGate) gain = phoneAppGain;
                if (peer.Route is TransportRouteKind.Usb or TransportRouteKind.WifiLan or TransportRouteKind.Tailscale)
                    await conn.RequestAsync(LogicalChannel.Control, "audio.volume", WireJson.Object(("value", gain)), slice.Token);
                if (!peers.IsCurrent(peer, PeerSessions.Audio))
                    return;
                var mixer = peer.Mixer;
                var start = peer.SupportsMixer ? new PeerAudioStart(48000, 2, 16, packetMs, profile.PrimeMs,
                    profile.RingCapacityMs, peer.Id, peer.PcId, peer.Generation, mixer.Gain, mixer.Muted) : null;
                streaming = peer.Bridge.RunAsync(conn, config.FixtureAudio && !externalPcmFeed, slice.Token, audioProfile: profile,
                    enableSilenceSleep: !config.FixtureAudio && !externalPcmFeed, startPayload: start,
                    localMixer: peer.SupportsMixer ? null : () => (peer.Mixer.Gain, peer.Mixer.Muted),
                    captureProcessor: !externalPcmFeed && (config.EnableWorldSenses || config.EnableAcousticGestures) ? samples =>
                    {
                        Senses.ObserveAudio(samples);
                        Gestures.ObserveAudio(samples);
                        soundBubble?.Process(samples);
                    } : soundBubble is null ? null : soundBubble.Process,
                    externalPcmFeed: externalPcmFeed);
                while (!streaming.IsCompleted && ShouldAudioLoopStream(peer, out bool curFeed) && curFeed == externalPcmFeed && packetMs == peers.PacketMs(peer))
                {
                    var changed = peer.AudioChanged.WaitAsync(slice.Token);
                    if (await Task.WhenAny(changed, streaming) == streaming)
                        break;
                    await changed;
                }
                if (streaming.IsCompleted)
                    await streaming;
                else
                {
                    await slice.CancelAsync();
                    try { await streaming; } catch (Exception) when (slice.IsCancellationRequested) { }
                    conn.DiscardPendingAudio();
                    try { await conn.RequestAsync(LogicalChannel.Control, "audio.stop", WireJson.Object(), ct, TimeSpan.FromSeconds(5)); }
                    catch (Exception) when (!ct.IsCancellationRequested) { }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && (ex is IOException or OperationCanceledException))
            {
                if (ReferenceEquals(peers.Selected, peer))
                    lock (stateGate) audioError = ex.Message;
                Log?.Invoke("Audio unavailable; control remains connected: " + ex.Message);
                await peer.AudioChanged.WaitAsync(ct);
            }
            finally
            {
                await slice.CancelAsync();
                if (streaming is not null)
                    try { await streaming; } catch (Exception) when (slice.IsCancellationRequested) { }
            }
        }
    }

    private async Task HeartbeatAsync(PeerSession peer, CancellationToken ct)
    {
        int consecutiveMisses = 0;
        while (true)
        {
            await Task.Delay(3000, ct);
            long started = Stopwatch.GetTimestamp();
            try
            {
                await peer.Connection.RequestAsync(LogicalChannel.Control, "ping", WireJson.Object(), ct, TimeSpan.FromSeconds(10));
                consecutiveMisses = 0;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (peer.Connection.ReceiveAge < TimeSpan.FromSeconds(25))
                    consecutiveMisses = 0;
                else if (++consecutiveMisses >= 3)
                    throw new IOException("Peer heartbeat timed out.");

                if (!peers.Renew(peer))
                    throw new IOException("Peer lease expired.");
                continue;
            }
            if (!peers.Renew(peer))
                throw new IOException("Peer lease expired.");
            if (ReferenceEquals(peers.Selected, peer))
                ActiveRoute.RecordRtt(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private async Task AudioSyncProbeLoopAsync(PeerSession peer, CancellationToken ct)
    {
        int statsTick = 0;
        // Run an initial calibration burst quickly so devices transition Calibrating -> Synchronized right away.
        await Task.Delay(350, ct);
        while (true)
        {
            if (!AudioSync.IsEnabled && !Surround.IsEnabled)
            {
                await Task.Delay(3000, ct);
                continue;
            }
            RegisterPeerInAudioSync(peer);
            try
            {
                long t1Us = Stopwatch.GetTimestamp() * 1_000_000L / Stopwatch.Frequency;
                var pong = await peer.Connection.RequestAsync(LogicalChannel.Control, "audio.sync.ping",
                    WireJson.Object(("t1HostSendUs", t1Us), ("clockGeneration", 1)), ct, TimeSpan.FromSeconds(4));
                long t4Us = Stopwatch.GetTimestamp() * 1_000_000L / Stopwatch.Frequency;
                if (pong.Body.TryGetProperty("t2DeviceRecvUs", out var t2El) &&
                    pong.Body.TryGetProperty("t3DeviceSendUs", out var t3El) &&
                    t2El.TryGetInt64(out long t2Us) && t3El.TryGetInt64(out long t3Us))
                {
                    int gen = pong.Body.TryGetProperty("clockGeneration", out var genEl) && genEl.TryGetInt32(out int g) ? g : 1;
                    AudioSync.IngestClockSample(peer.DeviceId, new AudioClockSample(t1Us, t2Us, t3Us, t4Us, gen));
                }
                if (pong.Body.TryGetProperty("hardwareOutputLatencyMs", out var hwEl) && hwEl.TryGetDouble(out double hwMs) && double.IsFinite(hwMs))
                {
                    AudioSync.UpdateReceiverPlayoutTelemetry(peer.DeviceId, hwMs, 0.0, 0, 0);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }

            if ((statsTick++ & 1) == 0 && AudioSync.IsEnabled)
            {
                try
                {
                    var st = await peer.Connection.RequestAsync(LogicalChannel.Control, "audio.stats", WireJson.Object(), ct, TimeSpan.FromSeconds(4));
                    double bufferedMs = st.Body.TryGetProperty("bufferedBytes", out var bufEl) && bufEl.TryGetDouble(out double bufB) ? bufB / 192.0 : 0.0;
                    long dropped = st.Body.TryGetProperty("droppedBytes", out var dropEl) && dropEl.TryGetInt64(out long dB) ? dB / 1920 : 0;
                    long silence = st.Body.TryGetProperty("silenceBytes", out var silEl) && silEl.TryGetInt64(out long sB) ? sB / 1920 : 0;
                    double hwMs = st.Body.TryGetProperty("hardwareOutputLatencyMs", out var hwEl) && hwEl.TryGetDouble(out double h) ? h : 18.0;
                    string? updatedRoute = null;
                    if (st.Body.TryGetProperty("routeTypes", out var rtEl) && rtEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in rtEl.EnumerateArray())
                        {
                            string? rt = item.GetString();
                            if (!string.IsNullOrWhiteSpace(rt) && rt.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase))
                            {
                                updatedRoute = "Bluetooth";
                                break;
                            }
                        }
                    }
                    AudioSync.UpdateReceiverPlayoutTelemetry(peer.DeviceId, hwMs, bufferedMs, silence, dropped, updatedRoute);
                    await PushAudioSyncConfigToPeerAsync(peer, AudioSync.GetSnapshot(), ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }

            await Task.Delay(3000, ct);
        }
    }

    private int GetTelemetryIntervalMs(PeerSession peer)
    {
        if (config.Transport == "localhost") return 1000;
        var vp = peer.Viewport;
        var prof = PowerProfile;
        if (vp.ScreenDimmed || string.Equals(vp.Tab, "ambient", StringComparison.OrdinalIgnoreCase))
            return prof == PowerProfile.Performance ? 5000 : 12_000;
        return prof switch
        {
            PowerProfile.Eco => 5000,
            PowerProfile.Performance => 1000,
            _ => 2500
        };
    }

    private async Task TelemetryLoopAsync(PeerSession peer, CancellationToken ct)
    {
        var c = peer.Connection;
        string? lastCapStatus = null;
        bool lastAutoPip = false;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var snap = await telemetryProvider.SampleAsync(ct);
                lock (stateGate) latestTelemetry = snap;
                await c.SendAsync(LogicalChannel.Diagnostics, Message.Create("system.telemetry", snap), ct);

                if (!ReferenceEquals(c, connection))
                {
                    await Task.Delay(GetTelemetryIntervalMs(peer), ct);
                    continue;
                }
                var ac = CurrentAudioControlState();
                if (ac.CaptureSignalStatus != lastCapStatus)
                {
                    lastCapStatus = ac.CaptureSignalStatus;
                    await PushAudioControlStateAsync(c, ct);
                }

                // Piggyback Eco Auto-PiP advisor, Automation Rules, and Charge Guard onto this single timer tick (0 extra threads!).
                var mediaState = Router.CurrentState;
                bool windowsPlaying = mediaState.Owner == PlaybackOwner.WindowsOwned;
                var hostLoad = new HostLoadMetrics(snap.CpuUsagePercent ?? 0, snap.MemoryUsedPercent ?? 0, PowerProfile, windowsPlaying);
                bool recommendPip = Offload.UpdateAutoPipAdvisor(hostLoad, config.Offload);
                if (recommendPip && !lastAutoPip)
                {
                    try
                    {
                        await c.SendAsync(LogicalChannel.Control, Message.Create("offload.pip.suggest", global::BackThread.Transport.WireJson.Object(
                            ("cpuPercent", snap.CpuUsagePercent),
                            ("reason", "Sustained high PC CPU while playing video — tap to hand off video to iPhone"))), ct);
                    }
                    catch { }
                }
                lastAutoPip = recommendPip;

                if (config.Rules.Length > 0)
                {
                    var route = ActiveRoute.Snapshot.Route;
                    var ruleInput = new RuleEvaluationInput(
                        CpuUsagePercent: snap.CpuUsagePercent,
                        MemoryUsedPercent: snap.MemoryUsedPercent,
                        MediaPlaying: windowsPlaying || mediaState.IsPlaying,
                        PhoneBatteryPercent: ActiveDevice?.BatteryLevel,
                        OnWifiRoute: route is TransportRouteKind.WifiLan or TransportRouteKind.Tailscale);

                    var cmds = Rules.Evaluate(config.Rules, ruleInput);
                    foreach (var cmd in cmds)
                    {
                        try
                        {
                            await c.SendAsync(LogicalChannel.Control, Message.Create("rule.action", cmd), ct);
                        }
                        catch { }
                    }
                }

                if (config.ChargeGuard.Enabled)
                {
                    _ = await ChargeGuard.EvaluateAndApplyAsync(
                        config.ChargeGuard,
                        async (actId, token) => { _ = await ActionAsync(actId, token); },
                        ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) when (!ct.IsCancellationRequested) { Log?.Invoke("Telemetry sample skipped: " + ex.Message); }

            await Task.Delay(GetTelemetryIntervalMs(peer), ct);
        }
    }

    private async Task MediaLoopAsync(Connection c, CancellationToken ct)
    {
        bool hasLastSnapshot = false;
        PlaybackOwner lastOwner = default;
        PlaybackMode lastMode = default;
        long lastGen = 0;
        string? lastProvider = null;
        string? lastSnapSource = null;
        string? lastSnapTitle = null;
        string? lastSnapArtist = null;
        string? lastSnapState = null;
        int lastSnapPosSec = 0;
        int lastSnapArtworkLen = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var snap = await media.SnapshotAsync();
                if (snap is null && Spotify.IsAuthenticated)
                {
                    try
                    {
                        var sp = await Spotify.GetPlaybackStateAsync(ct);
                        if (sp != null)
                        {
                            snap = new MediaSnapshot("spotify.webapi", sp.Title, sp.Artist, sp.Album, sp.IsPlaying ? "Playing" : "Paused", sp.PositionSeconds, sp.DurationSeconds, sp.CanControl, null, sp.CanControl, sp.CanControl, sp.CanControl, sp.CanControl);
                        }
                    }
                    catch { /* Do not interrupt session loop on transient Spotify polling failure. */ }
                }
                if (ReferenceEquals(c, connection))
                    Router.UpdateWindowsObservation(snap);
                if (!Router.ShouldSuppressWindowsMediaPush)
                {
                    var current = Router.CurrentState;
                    int posSec = (int)(snap?.PositionSeconds ?? 0);
                    int artworkLen = snap?.ArtworkBase64?.Length ?? 0;
                    bool changed = !hasLastSnapshot
                        || config.Transport == "localhost"
                        || current.Owner != lastOwner
                        || current.Mode != lastMode
                        || current.Generation != lastGen
                        || !string.Equals(current.Provider, lastProvider, StringComparison.Ordinal)
                        || !string.Equals(snap?.Source, lastSnapSource, StringComparison.Ordinal)
                        || !string.Equals(snap?.Title, lastSnapTitle, StringComparison.Ordinal)
                        || !string.Equals(snap?.Artist, lastSnapArtist, StringComparison.Ordinal)
                        || !string.Equals(snap?.State, lastSnapState, StringComparison.Ordinal)
                        || posSec != lastSnapPosSec
                        || artworkLen != lastSnapArtworkLen;

                    if (changed)
                    {
                        hasLastSnapshot = true;
                        lastOwner = current.Owner;
                        lastMode = current.Mode;
                        lastGen = current.Generation;
                        lastProvider = current.Provider;
                        lastSnapSource = snap?.Source;
                        lastSnapTitle = snap?.Title;
                        lastSnapArtist = snap?.Artist;
                        lastSnapState = snap?.State;
                        lastSnapPosSec = posSec;
                        lastSnapArtworkLen = artworkLen;

                        await c.SendAsync(LogicalChannel.Media, Message.Create("media.state", global::BackThread.Transport.WireJson.Object(
                            ("owner", current.Owner.ToString()),
                            ("mode", current.Mode.ToString()),
                            ("generation", current.Generation),
                            ("provider", current.Provider),
                            ("session", snap))), ct);
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { Log?.Invoke("Media update: " + ex.Message); }

            int waitMs = config.Transport == "localhost"
                ? 1000
                : PowerProfile == PowerProfile.Eco ? 4000 : 2000;
            try { await mediaChangedSignal.WaitAsync(waitMs, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }

    private async Task NotificationLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (peers.Selected is not null || OmniPush.IsEnabled)
                    await collector.CollectAsync(async (e, token) => { await PublishAsync(e, token); }, ct, config);
                await Task.Delay(2000, ct);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { Log?.Invoke("Windows notification collection unavailable: " + ex.Message + "; use the opt-in /v1/events API"); }
    }

    private async ValueTask ReceiveAsync(PeerSession peer, Frame f, Message? m, CancellationToken ct)
    {
        if (!peers.IsCurrent(peer, PeerSessions.Offload))
            return;
        if (f.Channel == LogicalChannel.Input)
        {
            Mesh.HandleIncomingInputFrame(peer.Id, f.Payload);
            return;
        }
        if (f.Channel == LogicalChannel.Audio)
        {
            if (Surround.IsEnabled && string.Equals(peer.DeviceId, Surround.ActiveAudioSourceNodeId, StringComparison.OrdinalIgnoreCase))
            {
                localSurroundRenderer?.EnqueuePcm(f.Payload);
                foreach (var target in peers.ReadyPeers())
                {
                    if (!string.Equals(target.DeviceId, peer.DeviceId, StringComparison.OrdinalIgnoreCase) && target.SupportsAudioReceiver)
                        target.Bridge.ObserveCapturedPcm(f.Payload);
                }
            }
            return;
        }
        peer.Worker.Receive(f, m);
        if (m is null)
            return;

        if (await Mesh.TryHandleMeshMessageAsync(peer.Id, f, m, peer.Connection, ct))
            return;

        if (m.Type == "event.publish")
        {
            var incoming = WireJson.Read<CompanionEvent>(m.Body);
            bool acceptedIncoming = false;
            if (incoming is not null)
            {
                var normalized = string.IsNullOrWhiteSpace(incoming.OriginDeviceId)
                    ? incoming with { OriginDeviceId = peer.DeviceId }
                    : incoming;
                var routed = events.Accept(normalized);
                if (routed is not null)
                {
                    acceptedIncoming = true;
                    notificationPreviews.Add(routed);
                    foreach (var target in peers.ReadyPeers())
                    {
                        if (string.Equals(target.DeviceId, routed.OriginDeviceId, StringComparison.OrdinalIgnoreCase) ||
                            ReferenceEquals(target, peer))
                            continue;
                        _ = SendIfConnectedAsync(target, LogicalChannel.Notifications,
                            Message.Create("event.publish", routed), ct);
                    }
                }
            }
            if (!string.IsNullOrEmpty(m.Id))
                await peer.Connection.SendAsync(f.Channel, Message.Create("ok",
                    WireJson.Object(("accepted", acceptedIncoming)), replyTo: m.Id), ct);
            return;
        }

        if (m.Type == "companion.surface.event")
        {
            var ev = WireJson.Read<CompanionSurfaceEvent>(m.Body);
            if (ev is not null)
                await Companion.HandleIncomingSurfaceEventAsync(peer.DeviceId, ev with { DeviceId = peer.DeviceId }, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(m.Id))
                await peer.Connection.SendAsync(f.Channel, Message.Create("ok", WireJson.Object(("accepted", ev is not null)), replyTo: m.Id), ct);
            return;
        }

        if (m.Type == "companion.portal.touch")
        {
            var req = WireJson.Read<PortalTouchRequest>(m.Body);
            if (req is not null)
                Companion.HandleIncomingPortalTouch(req);
            if (!string.IsNullOrEmpty(m.Id))
                await peer.Connection.SendAsync(f.Channel, Message.Create("ok", WireJson.Object(("accepted", req is not null)), replyTo: m.Id), ct);
            return;
        }

        if (m.Type == "companion.camera.result")
        {
            string b64 = m.Body.TryGetProperty("imageBase64", out var bEl) ? (bEl.GetString() ?? "") : "";
            string fname = m.Body.TryGetProperty("filename", out var fnEl) ? (fnEl.GetString() ?? "") : "";
            if (!string.IsNullOrWhiteSpace(b64))
            {
                try
                {
                    byte[] imgBytes = Convert.FromBase64String(b64);
                    await Companion.HandleIncomingCameraPhotoAsync(peer.DeviceId, fname, imgBytes, ct).ConfigureAwait(false);
                }
                catch { }
            }
            if (!string.IsNullOrEmpty(m.Id))
                await peer.Connection.SendAsync(f.Channel, Message.Create("ok", WireJson.Object(("saved", true)), replyTo: m.Id), ct);
            return;
        }

        if (m.Type == "peers.status" && peer.SupportsMixer)
        {
            if (m.Body.TryGetProperty("generation", out var gen) && gen.TryGetInt64(out var generation) &&
                generation == peer.Generation && m.Body.TryGetProperty("peerCount", out var count) &&
                count.TryGetInt32(out var reported) && reported is >= 1 and <= 8)
            {
                if (peer.ReportedPeerCount != reported)
                {
                    peer.SetPeerCount(reported);
                    peer.WakeAudio();
                }
            }
            return;
        }

        // Playback, deck actions, and host settings have a single owner. Read-only and peer health
        // traffic can use any live connection, and all replies go back on the originating connection.
        if ((!ReferenceEquals(peers.Selected, peer) || !peers.IsCurrent(peer, PeerSessions.Media)) && m.Type is not ("phone.health" or "client.viewport" or "audio.error"
            or "job.progress" or "audio.mixer.list" or "audio.control.get" or "deck.snapshot.get"))
        {
            if (!string.IsNullOrEmpty(m.Id))
                await peer.Connection.SendAsync(f.Channel, Message.Create("error",
                    WireJson.Object(("error", "This command requires the selected peer.")), replyTo: m.Id), ct);
            return;
        }
        if (m.Type == "audio.error")
        {
            string error = m.Body.TryGetProperty("error", out var value) ? value.GetString() ?? "Receiver audio failed" : "Receiver audio failed";
            if (ReferenceEquals(peers.Selected, peer))
                lock (stateGate) audioError = error;
            Log?.Invoke("Audio receiver: " + error); return;
        }
        if (m.Type == "job.progress") { var s = WireJson.Read<JobState>(m.Body); if (s != null) JobProgress?.Invoke(s); return; }

        if (m.Type == "client.viewport")
        {
            string tab = m.Body.TryGetProperty("tab", out var tEl) ? tEl.GetString() ?? "now" : "now";
            bool awake = !m.Body.TryGetProperty("awake", out var aEl) || aEl.GetBoolean();
            bool dimmed = m.Body.TryGetProperty("screenDimmed", out var dEl) && dEl.GetBoolean();
            peer.Viewport = new ClientViewportState(tab, awake, dimmed);
            return;
        }

        if (m.Type == "phone.health")
        {
            int? bat = m.Body.TryGetProperty("batteryLevel", out var bEl) && bEl.TryGetInt32(out int b) ? b : null;
            bool? chg = m.Body.TryGetProperty("batteryCharging", out var cEl) && cEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? cEl.GetBoolean() : null;
            string? thermal = m.Body.TryGetProperty("thermalState", out var thEl) ? thEl.GetString() : null;
            if (ReferenceEquals(peers.Selected, peer) && bat is int lv && chg is bool isChg)
                ChargeGuard.RecordPhoneBattery(lv, isChg, thermal);
            Devices.UpdateHealth(peer.DeviceId, thermal, bat, chg);
            return;
        }

        if (m.Type == "sensor.pod.gesture")
        {
            if (f.Channel == LogicalChannel.Control && f.Payload.Length <= 256 && peers.IsCurrent(peer, PeerSessions.Media))
                Gestures.ObserveTactile(m.Body);
            return;
        }

        if (m.Type == "sensor.pod.frame")
        {
            if (f.Channel == LogicalChannel.Control && f.Payload.Length <= 256 && peers.IsCurrent(peer, PeerSessions.Media))
                Senses.ObservePhone(m.Body);
            return;
        }

        if (m.Type == "audio.mixer.list")
        {
            var conn = peer.Connection;
            DispatchBounded(async () =>
            {
                try
                {
                    var sessions = ListPerAppAudio();
                    if (conn != null && !string.IsNullOrEmpty(m.Id))
                        await conn.SendAsync(f.Channel, Message.Create("ok", global::BackThread.Transport.WireJson.Object(("sessions", sessions)), replyTo: m.Id), ct);
                }
                catch { }
            });
            return;
        }

        if (m.Type == "audio.mixer.set")
        {
            int pid = m.Body.TryGetProperty("processId", out var pEl) && pEl.TryGetInt32(out int p) ? p : 0;
            float? vol = m.Body.TryGetProperty("volume", out var vEl) && vEl.ValueKind == JsonValueKind.Number ? (float)vEl.GetDouble() : null;
            bool? muted = m.Body.TryGetProperty("muted", out var muEl) && muEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? muEl.GetBoolean() : null;
            var conn = peer.Connection;
            DispatchBounded(async () =>
            {
                try
                {
                    var updated = SetPerAppAudio(pid, vol, muted);
                    if (conn != null && !string.IsNullOrEmpty(m.Id))
                    {
                        if (updated is not null) await conn.SendAsync(f.Channel, Message.Create("ok", updated, replyTo: m.Id), ct);
                        else await conn.SendAsync(f.Channel, Message.Create("error", global::BackThread.Transport.WireJson.Object(("error", "Audio session not found")), replyTo: m.Id), ct);
                    }
                }
                catch { }
            });
            return;
        }

        if (m.Type == "system.gpu")
        {
            var conn = peer.Connection;
            DispatchBounded(async () =>
            {
                try
                {
                    var gpus = SampleGpu();
                    if (conn != null && !string.IsNullOrEmpty(m.Id))
                        await conn.SendAsync(f.Channel, Message.Create("ok", global::BackThread.Transport.WireJson.Object(("gpus", gpus)), replyTo: m.Id), ct);
                }
                catch { }
            });
            return;
        }

        if (m.Type == "system.processes")
        {
            int limit = m.Body.TryGetProperty("limit", out var lEl) && lEl.TryGetInt32(out int lv) ? lv : 10;
            var conn = peer.Connection;
            DispatchBounded(async () =>
            {
                try
                {
                    var procs = SampleProcesses(limit);
                    if (conn != null && !string.IsNullOrEmpty(m.Id))
                        await conn.SendAsync(f.Channel, Message.Create("ok", global::BackThread.Transport.WireJson.Object(("processes", procs)), replyTo: m.Id), ct);
                }
                catch { }
            });
            return;
        }

        if (m.Type == "system.dev")
        {
            var conn = peer.Connection;
            DispatchBounded(async () =>
            {
                try
                {
                    var dev = await SampleDevSessionsAsync(ct);
                    if (conn != null && !string.IsNullOrEmpty(m.Id))
                        await conn.SendAsync(f.Channel, Message.Create("ok", dev, replyTo: m.Id), ct);
                }
                catch { }
            });
            return;
        }

        if (m.Type == "feed.proxy")
        {
            string? feedUrl = m.Body.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
            var conn = peer.Connection;
            DispatchBounded(async () =>
            {
                try
                {
                    var res = await FetchSafeFeedAsync(feedUrl, ct);
                    if (conn != null && !string.IsNullOrEmpty(m.Id))
                    {
                        if (res.Error is null)
                            await conn.SendAsync(f.Channel, Message.Create("ok", global::BackThread.Transport.WireJson.Object(("status", res.StatusCode), ("contentType", res.ContentType), ("bodyBase64", Convert.ToBase64String(res.Body))), replyTo: m.Id), ct);
                        else
                            await conn.SendAsync(f.Channel, Message.Create("error", global::BackThread.Transport.WireJson.Object(("status", res.StatusCode), ("error", res.Error)), replyTo: m.Id), ct);
                    }
                }
                catch { }
            });
            return;
        }

        if (m.Type == "rules.pause")
        {
            int minutes = m.Body.TryGetProperty("minutes", out var minEl) && minEl.TryGetInt32(out int mv) ? mv : 60;
            PauseRules(minutes);
            var conn = peer.Connection;
            if (conn != null && !string.IsNullOrEmpty(m.Id))
                await conn.SendAsync(f.Channel, Message.Create("ok", GetRulesStatus(), replyTo: m.Id), ct);
            return;
        }

        if (m.Type == "media.handoff.status")
        {
            var update = WireJson.Read<HandoffStatusUpdate>(m.Body);
            if (update != null) DispatchBounded(async () =>
            {
                if (ReferenceEquals(peers.Selected, peer) && peers.IsCurrent(peer, PeerSessions.Media))
                    await Router.ProcessHandoffStatusAsync(update, ct);
            });
            return;
        }
        if (m.Type == "media.player.state")
        {
            string sid = m.Body.TryGetProperty("sessionId", out var pSid) ? pSid.GetString() ?? "" : "";
            long gen = m.Body.TryGetProperty("generation", out var pGen) ? pGen.GetInt64() : 0;
            bool playing = m.Body.TryGetProperty("isPlaying", out var pPlay) && pPlay.GetBoolean();
            double pos = m.Body.TryGetProperty("positionSeconds", out var pPos) ? pPos.GetDouble() : 0;
            double dur = m.Body.TryGetProperty("durationSeconds", out var pDur) ? pDur.GetDouble() : 0;
            double buf = m.Body.TryGetProperty("bufferedSeconds", out var pBuf) ? pBuf.GetDouble() : 0;
            bool ready = m.Body.TryGetProperty("readyForDisplay", out var pReady) && pReady.GetBoolean();
            int vw = m.Body.TryGetProperty("videoWidth", out var pVw) ? pVw.GetInt32() : 0;
            int vh = m.Body.TryGetProperty("videoHeight", out var pVh) ? pVh.GetInt32() : 0;
            Router.ProcessPlayerTelemetry(sid, gen, playing, pos, dur, buf, ready, vw, vh);
            return;
        }
        if (m.Type == "media.buffered.request")
        {
            var conn = peer.Connection; if (conn is null) return;
            if (!await bufferedRequests.WaitAsync(0, ct)) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    string streamId = m.Body.GetProperty("streamId").GetString()!;
                    long gen = m.Body.GetProperty("generation").GetInt64();
                    long offset = m.Body.GetProperty("offset").GetInt64();
                    int len = m.Body.TryGetProperty("length", out var l) ? l.GetInt32() : BufferedMediaSource.MaxChunkBytes;
                    var res = await Router.ServeBufferedChunkAsync(streamId, gen, offset, len, conn, ct);
                    if (!string.IsNullOrEmpty(m.Id))
                        await conn.SendAsync(f.Channel, Message.Create(res.Found ? "ok" : "error", res.Found ? res : global::BackThread.Transport.WireJson.Object(("error", res.Error)), replyTo: m.Id), ct);
                }
                catch { }
                finally { bufferedRequests.Release(); }
            }, CancellationToken.None);
            return;
        }
        if (m.Type == "media.return_to_windows")
        {
            bool resume = m.Body.TryGetProperty("resumeWindows", out var r) && r.GetBoolean();
            var conn = peer.Connection;
            DispatchBounded(async () =>
            {
                try
                {
                    var settled = await Router.ReturnToWindowsAsync(null, resume, ct);
                    SignalMediaChanged();
                    if (conn != null && !string.IsNullOrEmpty(m.Id))
                        await conn.SendAsync(f.Channel, Message.Create("ok", global::BackThread.Transport.WireJson.Object(
                            ("returned", true),
                            ("owner", settled.Owner.ToString())), replyTo: m.Id), ct);
                }
                catch { }
            });
            return;
        }
        if (m.Type == "media.offload.request")
        {
            string? requestedUrl = m.Body.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String ? uEl.GetString() : null;
            double? seekOverride = m.Body.TryGetProperty("seekSeconds", out var sEl) && sEl.ValueKind == JsonValueKind.Number ? sEl.GetDouble() : null;
            var conn = peer.Connection;
            DispatchBounded(async () =>
            {
                try
                {
                    var result = await OffloadCurrentWindowsMediaAsync(requestedUrl, seekOverride, ct).ConfigureAwait(false);
                    if (result.Stage == HandoffStage.Failed)
                    {
                        string failMsg = result.Error ?? "Không thể chuyển luồng video sang iPhone.";
                        Log?.Invoke($"[Offload] Failed: {failMsg}");
                        if (conn != null)
                        {
                            var errBody = global::BackThread.Transport.WireJson.Object(("error", failMsg));
                            if (!string.IsNullOrEmpty(m.Id))
                                await conn.SendAsync(f.Channel, Message.Create("error", errBody, replyTo: m.Id), ct);
                            else
                                await conn.SendAsync(LogicalChannel.Control, Message.Create("error", errBody), ct);
                        }
                        return;
                    }
                    if (conn != null && !string.IsNullOrEmpty(m.Id))
                        await conn.SendAsync(f.Channel, Message.Create("ok", global::BackThread.Transport.WireJson.Object(
                            ("accepted", true),
                            ("sessionId", result.SessionId),
                            ("stage", result.Stage.ToString()),
                            ("mode", result.Mode.ToString())), replyTo: m.Id), ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Log?.Invoke($"[Offload] Error: {ex.Message}");
                    if (conn != null)
                    {
                        try
                        {
                            var errBody = global::BackThread.Transport.WireJson.Object(("error", ex.Message));
                            if (!string.IsNullOrEmpty(m.Id))
                                await conn.SendAsync(f.Channel, Message.Create("error", errBody, replyTo: m.Id), ct);
                            else
                                await conn.SendAsync(LogicalChannel.Control, Message.Create("error", errBody), ct);
                        }
                        catch { }
                    }
                }
            });
            return;
        }
        if (m.Type == "media.focus.set")
        {
            string? pol = m.Body.TryGetProperty("policy", out var pPol) ? pPol.GetString() : null;
            if (!string.IsNullOrWhiteSpace(pol) && Enum.TryParse<AudioFocusPolicy>(pol, true, out var parsed))
            {
                var conn = peer.Connection;
                DispatchBounded(async () =>
                {
                    try
                    {
                        var updated = await Router.SetFocusPolicyAsync(parsed, null, ct);
                        if (conn != null && !string.IsNullOrEmpty(m.Id))
                            await conn.SendAsync(f.Channel, Message.Create("ok", updated, replyTo: m.Id), ct);
                    }
                    catch { }
                });
            }
            return;
        }

        if (m.Type == "audio.output.set")
        {
            string? modeRaw = m.Body.TryGetProperty("mode", out var mEl) ? mEl.GetString() : null;
            var conn = peer.Connection;
            DispatchBounded(async () =>
            {
                try
                {
                    if (!Enum.TryParse<AudioOutputMode>(modeRaw, true, out var parsed) || !Enum.IsDefined(parsed))
                    {
                        if (conn != null && !string.IsNullOrEmpty(m.Id))
                            await conn.SendAsync(f.Channel, Message.Create("error", global::BackThread.Transport.WireJson.Object(("error", "Invalid audio output mode")), replyTo: m.Id), ct);
                        return;
                    }
                    var ac = await SetAudioOutputModeAsync(parsed, ct);
                    if (conn != null && !string.IsNullOrEmpty(m.Id))
                        await conn.SendAsync(f.Channel, Message.Create("ok", ac, replyTo: m.Id), ct);
                }
                catch { }
            });
            return;
        }
        if (m.Type == "audio.volume.set")
        {
            float val = m.Body.TryGetProperty("value", out var vEl) && vEl.ValueKind == JsonValueKind.Number ? (float)vEl.GetDouble() : float.NaN;
            string? layer = m.Body.TryGetProperty("layer", out var lEl) ? lEl.GetString() : null;
            bool? muted = m.Body.TryGetProperty("muted", out var mEl) && (mEl.ValueKind == JsonValueKind.True || mEl.ValueKind == JsonValueKind.False) ? mEl.GetBoolean() : null;
            long? revision = m.Body.TryGetProperty("revision", out var rEl) && rEl.ValueKind == JsonValueKind.Number ? rEl.GetInt64() : null;
            string? origin = m.Body.TryGetProperty("origin", out var oEl) ? oEl.GetString() : null;
            var conn = peer.Connection;
            DispatchBounded(async () =>
            {
                try
                {
                    if (!float.IsFinite(val) || val is < 0f or > 1f)
                    {
                        if (conn != null && !string.IsNullOrEmpty(m.Id))
                            await conn.SendAsync(f.Channel, Message.Create("error", global::BackThread.Transport.WireJson.Object(("error", "Volume must be between 0 and 1")), replyTo: m.Id), ct);
                        return;
                    }
                    if (string.Equals(origin, "phone", StringComparison.OrdinalIgnoreCase))
                    {
                        var decision = volumeSync.ProcessUpdate(VolumeUpdateOrigin.Phone, val, muted ?? volumeSync.Muted, revision);
                        if (!decision.Accepted)
                        {
                            if (conn != null && !string.IsNullOrEmpty(m.Id))
                                await conn.SendAsync(f.Channel, Message.Create("ok", CurrentAudioControlState(), replyTo: m.Id), ct);
                            return;
                        }
                        if (muted.HasValue)
                        {
                            AudioOutputMode curMode;
                            lock (stateGate) curMode = audioOutputMode;
                            if (curMode != AudioOutputMode.PhoneOnly)
                                endpointAudio.SetMuted(muted.Value);
                        }
                    }
                    var ac = await SetVolumeAsync(val, layer, ct);
                    if (conn != null && !string.IsNullOrEmpty(m.Id))
                        await conn.SendAsync(f.Channel, Message.Create("ok", ac, replyTo: m.Id), ct);
                }
                catch (Exception ex)
                {
                    if (conn != null && !string.IsNullOrEmpty(m.Id))
                        try { await conn.SendAsync(f.Channel, Message.Create("error", global::BackThread.Transport.WireJson.Object(("error", ex.Message)), replyTo: m.Id), ct); } catch { }
                }
            });
            return;
        }
        if (m.Type == "audio.control.get")
        {
            var conn = peer.Connection;
            if (conn != null && !string.IsNullOrEmpty(m.Id))
                await conn.SendAsync(f.Channel, Message.Create("ok", CurrentAudioControlState(), replyTo: m.Id), ct);
            return;
        }

        if (m.Type == "deck.snapshot.get")
        {
            var conn = peer.Connection;
            if (conn != null && !string.IsNullOrEmpty(m.Id))
                await conn.SendAsync(f.Channel, Message.Create("ok", StreamDeck.BuildRemoteSnapshot(deviceConnected: true), replyTo: m.Id), ct);
            return;
        }

        if (m.Type == "deck.profile.set")
        {
            string? pid = m.Body.TryGetProperty("profileId", out var pe) ? pe.GetString() : null;
            if (!string.IsNullOrWhiteSpace(pid))
                StreamDeck.SetActiveProfile(pid);
            var conn = peer.Connection;
            if (conn != null && !string.IsNullOrEmpty(m.Id))
                await conn.SendAsync(f.Channel, Message.Create("ok", StreamDeck.BuildRemoteSnapshot(deviceConnected: true), replyTo: m.Id), ct);
            return;
        }

        if (m.Type == "deck.invoke")
        {
            string tileId = m.Body.TryGetProperty("tileId", out var te) ? te.GetString() ?? "" : "";
            var conn = peer.Connection;
            if (string.IsNullOrWhiteSpace(tileId))
            {
                if (conn != null && !string.IsNullOrEmpty(m.Id))
                    await conn.SendAsync(f.Channel, Message.Create("error", global::BackThread.Transport.WireJson.Object(("error", "tileId is required")), replyTo: m.Id), ct);
                return;
            }
            var exec = await StreamDeck.ExecuteTileAsync(tileId, this, OnOpenDashboardPageRequested, ct).ConfigureAwait(false);
            if (conn != null && !string.IsNullOrEmpty(m.Id))
                await conn.SendAsync(f.Channel, Message.Create("ok", exec, replyTo: m.Id), ct);
            return;
        }

        if (m.Type is not ("media.command" or "action.invoke")) return;
        // Dispatch without blocking the protocol reader, since actions can issue agent requests.
        if (!await actions.WaitAsync(0, ct)) { await peer.Connection.SendAsync(f.Channel, Message.Create("error", global::BackThread.Transport.WireJson.Object(("error", "An action is already running")), replyTo: m.Id), ct); return; }
        DispatchBounded(ExecuteAndReplyAsync);
        async Task ExecuteAndReplyAsync()
        {
            var c = peer.Connection;
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(peers.Selected, peer) || !peers.IsCurrent(peer, PeerSessions.Media))
                    throw new InvalidDataException("The peer session is no longer selected.");
                object result;
                if (m.Type == "media.command")
                {
                    string cmd = m.Body.GetProperty("command").GetString()!;
                    double sec = m.Body.TryGetProperty("seconds", out var s) ? s.GetDouble() : 0;
                    string? src = m.Body.TryGetProperty("source", out var sr) ? sr.GetString() : null;
                    bool success = await ExecuteCommandDirectAsync(cmd, sec, src, ct);
                    result = global::BackThread.Transport.WireJson.Object(("success", success));
                }
                else
                {
                    result = await ActionAsync(m.Body.GetProperty("actionId").GetString()!, ct);
                }
                if (c != null) await c.SendAsync(f.Channel, Message.Create("ok", result, replyTo: m.Id), ct);
            }
            catch (Exception ex) { if (c != null) try { await c.SendAsync(f.Channel, Message.Create("error", global::BackThread.Transport.WireJson.Object(("error", ex.Message)), replyTo: m.Id), ct); } catch (Exception) when (ct.IsCancellationRequested) { } }
            finally { actions.Release(); }
        }
    }

    private async Task<bool> ExecuteCommandDirectAsync(string command, double seconds, string? source, CancellationToken ct)
    {
        if (string.Equals(source, "spotify.webapi", StringComparison.OrdinalIgnoreCase) && Spotify.IsAuthenticated)
        {
            switch (command)
            {
                case "play": await Spotify.PlayAsync(ct: ct); return true;
                case "pause": await Spotify.PauseAsync(ct); return true;
                case "toggle":
                    var st = await Spotify.GetPlaybackStateAsync(ct);
                    if (st?.IsPlaying == true) await Spotify.PauseAsync(ct);
                    else await Spotify.PlayAsync(ct: ct);
                    return true;
                case "next": await Spotify.NextAsync(ct); return true;
                case "previous": await Spotify.PreviousAsync(ct); return true;
                case "seek": await Spotify.SeekAsync(seconds, ct); return true;
            }
        }
        return await media.CommandAsync(command, seconds, source);
    }

    private async Task PauseWindowsSourceAsync(string? source)
    {
        await ExecuteCommandDirectAsync("pause", 0, source, CancellationToken.None);
    }

    private async Task ResumeWindowsSourceAsync(string? source, double? positionSeconds)
    {
        if (positionSeconds is > 0)
            await ExecuteCommandDirectAsync("seek", positionSeconds.Value, source, CancellationToken.None);
        await ExecuteCommandDirectAsync("play", 0, source, CancellationToken.None);
    }

    private async Task ExecuteWindowsMediaCommandAsync(string command, string? secondsStr, string? source)
    {
        double sec = double.TryParse(secondsStr, System.Globalization.CultureInfo.InvariantCulture, out double parsed) ? parsed : 0;
        await ExecuteCommandDirectAsync(command, sec, source, CancellationToken.None);
    }

    public async Task<object> ActionAsync(string id, CancellationToken ct)
    {
        var action = config.Actions.SingleOrDefault(a => a.Id == id) ?? throw new UnauthorizedAccessException("Action is not in the local allowlist");
        switch (action.Kind)
        {
            case "media.toggle": return global::BackThread.Transport.WireJson.Object(("success", await media.CommandAsync("toggle")));
            case "microphone.toggleMute":
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Microphone mute requires Windows");
                return ToggleWindowsMicrophoneMute();
            case "launch":
                if (action.Executable is null || !Path.IsPathFullyQualified(action.Executable) || !File.Exists(action.Executable) || !action.Executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Configure a full path to an executable");
                var start = new ProcessStartInfo(action.Executable) { UseShellExecute = false, CreateNoWindow = true };
                foreach (var arg in action.Arguments ?? []) start.ArgumentList.Add(arg);
                using (var process = Process.Start(start))
                {
                    WindowsJobObject.Track(process);
                    return global::BackThread.Transport.WireJson.Object(("launched", process != null));
                }
            default: throw new InvalidDataException("Unsupported action kind");
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static object ToggleWindowsMicrophoneMute()
    {
        return global::BackThread.Transport.WireJson.Object(("muted", WindowsEndpointAudio.ToggleDefaultMicrophoneMute()));
    }

    public async Task<object> PublishAsync(CompanionEvent e, CancellationToken ct)
    {
        var withOrigin = string.IsNullOrWhiteSpace(e.OriginDeviceId)
            ? e with { OriginDeviceId = Mesh.LocalNodeId }
            : e;
        var accepted = events.Accept(withOrigin); if (accepted is null) return global::BackThread.Transport.WireJson.Object(("accepted", false));

        bool omniSent = false;
        if (OmniPush.IsEnabled)
        {
            try
            {
                string rawAppName = string.IsNullOrWhiteSpace(accepted.AppName) ? "" : accepted.AppName!.Trim();
                string iosAppId = ResolveIosNotificationAppId(accepted.Source, rawAppName);
                bool hasCustomApp = rawAppName.Length > 0 && !rawAppName.Equals("BackThread", StringComparison.OrdinalIgnoreCase);
                string rawTitle = string.IsNullOrWhiteSpace(accepted.Title) ? "" : accepted.Title.Trim();
                string alertTitle = hasCustomApp
                    ? rawAppName
                    : (rawTitle.Length > 0 ? rawTitle : "Thông báo Windows");
                string alertSubtitle = hasCustomApp && rawTitle.Length > 0 && !rawTitle.Equals(rawAppName, StringComparison.OrdinalIgnoreCase)
                    ? rawTitle
                    : "";
                var omniResult = await OmniPush.SendAlertAsync(
                    appId: iosAppId,
                    appName: hasCustomApp ? rawAppName : "BackThread",
                    title: alertTitle,
                    body: accepted.Body,
                    category: accepted.Category ?? "windows.toast",
                    priority: accepted.Priority,
                    redactWhenLocked: accepted.Sensitive,
                    ct: ct,
                    subtitle: alertSubtitle).ConfigureAwait(false);
                omniSent = omniResult.Sent;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log?.Invoke("OmniPush publish warning: " + ex.Message);
            }
        }

        // Unified Notification Mesh fan-out to other non-origin ready peers (best effort).
        foreach (var peer in peers.ReadyPeers())
        {
            if (ReferenceEquals(peer, peers.Selected) ||
                string.Equals(peer.DeviceId, accepted.OriginDeviceId, StringComparison.OrdinalIgnoreCase))
                continue;
            _ = SendIfConnectedAsync(peer, LogicalChannel.Notifications, Message.Create("event.publish", accepted), ct);
        }

        var c = connection;
        if (c is null)
        {
            if (omniSent)
            {
                notificationPreviews.Add(accepted);
                return global::BackThread.Transport.WireJson.Object(("accepted", true), ("omniPushSent", true));
            }
            throw new IOException("Agent is not connected");
        }

        var reply = await c.RequestAsync(LogicalChannel.Notifications, "event.publish", accepted, ct);
        if (reply.Body.TryGetProperty("accepted", out var acknowledged) && acknowledged.ValueKind == JsonValueKind.True)
            notificationPreviews.Add(accepted);
        return reply.Body;
    }

    public static string ResolveIosNotificationAppId(string? source, string? appName)
    {
        string src = (source ?? "").Trim();
        int plIdx = src.IndexOf("YourPhoneNotifications_", StringComparison.OrdinalIgnoreCase);
        if (plIdx >= 0)
        {
            string pkg = src[(plIdx + "YourPhoneNotifications_".Length)..].Trim();
            if (pkg.Length > 0 && !pkg.Contains('!') && !pkg.Contains(' ') && pkg.Contains('.'))
            {
                return pkg.ToLowerInvariant() switch
                {
                    "com.facebook.orca" => "com.facebook.Messenger",
                    "com.zing.zalo" => "vn.com.vng.zingalo",
                    "com.google.android.youtube" => "com.google.ios.youtube",
                    "org.telegram.messenger" => "ph.telegra.Telegraph",
                    "com.discord" => "com.hammerandchisel.discord",
                    "com.google.android.gm" => "com.google.Gmail",
                    "com.instagram.android" => "com.burbn.instagram",
                    "com.zhiliaoapp.musically" or "com.ss.android.ugc.trill" => "com.zhiliaoapp.musically",
                    "com.whatsapp" => "net.whatsapp.WhatsApp",
                    "com.shopee.vn" => "com.beeasy.shopee.vn",
                    _ => pkg
                };
            }
        }

        string appLower = (appName ?? "").Trim().ToLowerInvariant();
        if (appLower.Length > 0)
        {
            if (appLower.Contains("zalo", StringComparison.Ordinal)) return "vn.com.vng.zingalo";
            if (appLower.Contains("messenger", StringComparison.Ordinal)) return "com.facebook.Messenger";
            if (appLower.Contains("facebook", StringComparison.Ordinal)) return "com.facebook.Facebook";
            if (appLower.Contains("youtube", StringComparison.Ordinal)) return "com.google.ios.youtube";
            if (appLower.Contains("telegram", StringComparison.Ordinal)) return "ph.telegra.Telegraph";
            if (appLower.Contains("discord", StringComparison.Ordinal)) return "com.hammerandchisel.discord";
            if (appLower.Contains("gmail", StringComparison.Ordinal)) return "com.google.Gmail";
            if (appLower.Contains("instagram", StringComparison.Ordinal)) return "com.burbn.instagram";
            if (appLower.Contains("tiktok", StringComparison.Ordinal)) return "com.zhiliaoapp.musically";
            if (appLower.Contains("whatsapp", StringComparison.Ordinal)) return "net.whatsapp.WhatsApp";
            if (appLower.Contains("shopee", StringComparison.Ordinal)) return "com.beeasy.shopee.vn";
            if (appLower is "messages" or "tin nhắn" or "sms") return "com.apple.MobileSMS";
            if (appLower is "mail") return "com.apple.mobilemail";
        }

        if (src.Contains('.') && !src.Contains('!') && !src.Contains(' ') && !src.StartsWith("electron.app.", StringComparison.OrdinalIgnoreCase))
            return src;

        return "app.backthread.companion";
    }

    public async Task<OmniPushHealthSnapshot> SendTestNotificationAsync(CancellationToken ct)
    {
        var health = await OmniPush.CheckHealthAsync(ct).ConfigureAwait(false);
        string title = "Đồng bộ thông báo đã sẵn sàng";
        string subtitle = $"Từ {Environment.MachineName}";
        string body = "Thông báo Windows sẽ hiển thị tức thì trên iPhone.";

        bool alertSent = false;
        string summary = health.Summary;
        if (OmniPush.IsEnabled)
        {
            var dispatch = await OmniPush.SendAlertAsync(
                appId: "app.backthread.companion",
                appName: "BackThread",
                title: title,
                body: body,
                category: "backthread.test",
                priority: 2,
                redactWhenLocked: false,
                ct: ct,
                subtitle: subtitle).ConfigureAwait(false);
            alertSent = dispatch.Sent;
            if (!string.IsNullOrWhiteSpace(dispatch.Summary))
                summary = dispatch.Summary;
        }

        bool peerNotified = false;
        if (connection is { } c)
        {
            try
            {
                var nowSec = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                var evt = new BackThread.Events.CompanionEvent(
                    Id: "bt-test-" + Guid.NewGuid().ToString("N")[..12],
                    Source: "app.backthread.companion",
                    Title: title,
                    Body: body,
                    Priority: 2,
                    ExpiresUtc: nowSec.AddMinutes(3),
                    Sensitive: false,
                    AppName: "BackThread",
                    Category: "backthread.test",
                    CreatedUtc: nowSec);
                var reply = await c.RequestAsync(LogicalChannel.Notifications, "event.publish", evt, ct).ConfigureAwait(false);
                peerNotified = reply.Body.TryGetProperty("accepted", out var ack) && ack.ValueKind == JsonValueKind.True;
            }
            catch { }
        }

        return health with
        {
            Healthy = health.Healthy || peerNotified,
            Summary = summary,
            TestAlertSent = alertSent,
            BackThreadPeerNotified = peerNotified
        };
    }

    public CompanionEvent[] History() => events.History();

    public Task<object> HandoffAsync(string url, CancellationToken ct) =>
        SubmitMediaTaskAsync(new MediaSubmissionRequest(Url: url, Mode: PlaybackMode.Auto, QualityCap: config.DefaultQualityCap, KeepScreenAwake: config.KeepScreenAwakeDuringVideo, AutoPauseWindowsOnConfirm: config.PauseWindowsOnConfirmedHandoff), ct);

    public Task<MediaSessionState> SubmitMediaAsync(MediaSubmissionRequest request, CancellationToken ct)
    {
        if (request.Mode is PlaybackMode.Auto or PlaybackMode.DirectInternet
            && !string.IsNullOrWhiteSpace(request.Url)
            && peers.Selected?.Route is TransportRouteKind.WifiLan or TransportRouteKind.Tailscale)
        {
            Router.DeviceHasInternet = true;
        }
        var resolved = request with
        {
            QualityCap = request.QualityCap ?? config.DefaultQualityCap,
            KeepScreenAwake = request.KeepScreenAwake ?? config.KeepScreenAwakeDuringVideo
        };
        return Router.SubmitAsync(resolved, connection, ct);
    }

    public async Task<MediaSessionState> OffloadCurrentWindowsMediaAsync(string? explicitUrl, double? seekOverrideSeconds, CancellationToken ct)
    {
        // Phone explicitly initiated or requested direct internet playback, overriding any legacy config default.
        Router.DeviceHasInternet = true;
        if (!string.IsNullOrWhiteSpace(explicitUrl))
        {
            return await SubmitMediaAsync(new MediaSubmissionRequest(
                Url: explicitUrl.Trim(),
                Mode: PlaybackMode.DirectInternet,
                StartPositionSeconds: Math.Max(0, seekOverrideSeconds ?? 0),
                AutoPauseWindowsOnConfirm: true), ct).ConfigureAwait(false);
        }

        var snap = await GetCurrentWindowsMediaSnapshotAsync(ct).ConfigureAwait(false);
        double startSeconds = Math.Max(0, seekOverrideSeconds ?? snap?.PositionSeconds ?? 0);

        if (TryExtractSupportedVideoUrl(TryReadClipboardText(), out var clipUri) && clipUri is not null)
        {
            string lowerPath = clipUri.AbsolutePath.ToLowerInvariant();
            if (lowerPath.EndsWith(".mp4", StringComparison.Ordinal)
                || lowerPath.EndsWith(".m3u8", StringComparison.Ordinal)
                || lowerPath.EndsWith(".mov", StringComparison.Ordinal)
                || lowerPath.EndsWith(".m4v", StringComparison.Ordinal))
            {
                return await SubmitMediaAsync(new MediaSubmissionRequest(
                    Url: clipUri.AbsoluteUri,
                    Mode: PlaybackMode.DirectInternet,
                    Title: string.IsNullOrWhiteSpace(snap?.Title) ? clipUri.Host : snap.Title,
                    Artist: snap?.Artist,
                    StartPositionSeconds: startSeconds,
                    AutoPauseWindowsOnConfirm: true), ct).ConfigureAwait(false);
            }

            if (!StreamResolver.IsAvailable)
                await StreamResolver.EnsureInstalledAsync(ct).ConfigureAwait(false);

            Log?.Invoke($"[Offload] Resolving clipboard video URL {clipUri.Host} (pos={startSeconds:0.0}s)...");
            var resolvedUrl = await StreamResolver.ResolveAsync(clipUri, config.DefaultQualityCap, ct).ConfigureAwait(false);
            if (resolvedUrl is null)
            {
                throw new InvalidOperationException(
                    "Không thể trích xuất trực tiếp video từ link vừa copy (video riêng tư hoặc yêu cầu đăng nhập). Hãy thử video công khai hoặc dán link trực tiếp.");
            }

            double urlStart = Math.Max(0, seekOverrideSeconds ?? (resolvedUrl.StartSeconds > 0 ? resolvedUrl.StartSeconds : (snap?.PositionSeconds ?? 0)));
            return await SubmitMediaAsync(new MediaSubmissionRequest(
                Url: resolvedUrl.StreamUrl.AbsoluteUri,
                Mode: PlaybackMode.DirectInternet,
                Title: !string.IsNullOrWhiteSpace(resolvedUrl.Title) ? resolvedUrl.Title : (snap?.Title ?? clipUri.Host),
                Artist: !string.IsNullOrWhiteSpace(resolvedUrl.Artist) ? resolvedUrl.Artist : snap?.Artist,
                AutoPauseWindowsOnConfirm: true,
                StartPositionSeconds: urlStart,
                MimeType: resolvedUrl.MimeType), ct).ConfigureAwait(false);
        }

        if (snap is null || string.IsNullOrWhiteSpace(snap.Title))
            throw new InvalidOperationException("Không phát hiện video/nhạc đang phát trên PC để chuyển sang iPhone.");

        string cleanTitle = snap.Title.Trim();
        if (cleanTitle.EndsWith(" - YouTube", StringComparison.OrdinalIgnoreCase))
            cleanTitle = cleanTitle[..^" - YouTube".Length].Trim();

        if (IsAmbiguousOrNonSearchableMedia(cleanTitle, snap.Artist, snap.Source))
        {
            throw new InvalidOperationException(
                "Video Facebook/MXH không tìm theo tiêu đề được — hãy copy link video trên PC (Ctrl+C) rồi bấm lại 'Phát trên ĐT', hoặc dán link vào mục Media & PiP.");
        }

        if (!StreamResolver.IsAvailable)
            await StreamResolver.EnsureInstalledAsync(ct).ConfigureAwait(false);

        string query = string.IsNullOrWhiteSpace(snap.Artist)
            ? cleanTitle
            : $"{cleanTitle} {snap.Artist.Trim()}";

        Log?.Invoke($"[Offload] Searching YouTube stream for \"{cleanTitle}\" (pos={startSeconds:0.0}s)...");
        var resolved = await StreamResolver.SearchAndResolveAsync(query, config.DefaultQualityCap, ct).ConfigureAwait(false);
        if (resolved is null)
            throw new InvalidOperationException($"Không tìm được luồng video trực tiếp cho \"{cleanTitle}\". Hãy copy link video trên PC (Ctrl+C) rồi bấm lại.");

        if (!TitlesHaveReasonableOverlap(cleanTitle, resolved.Title))
        {
            throw new InvalidOperationException(
                $"Không tìm thấy đúng video \"{cleanTitle}\" trên YouTube (kết quả không khớp). Hãy copy link video trên PC (Ctrl+C) rồi bấm lại.");
        }

        Log?.Invoke($"[Offload] Resolved {(resolved.IsHls ? "HLS" : "MP4")} stream ({resolved.MimeType}) for \"{cleanTitle}\".");
        return await SubmitMediaAsync(new MediaSubmissionRequest(
            Url: resolved.StreamUrl.AbsoluteUri,
            Mode: PlaybackMode.DirectInternet,
            Title: cleanTitle,
            Artist: string.IsNullOrWhiteSpace(snap.Artist) ? resolved.Artist : snap.Artist,
            AutoPauseWindowsOnConfirm: true,
            StartPositionSeconds: startSeconds,
            MimeType: resolved.MimeType), ct).ConfigureAwait(false);
    }

    public static bool TryExtractSupportedVideoUrl(string? raw, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string trimmed = raw.Trim();
        if (trimmed.Length > 2048 || trimmed.IndexOfAny(['\r', '\n', ' ', '\t']) >= 0)
            return false;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var candidate))
            return false;
        if ((candidate.Scheme != Uri.UriSchemeHttps && candidate.Scheme != Uri.UriSchemeHttp) || !string.IsNullOrEmpty(candidate.UserInfo))
            return false;

        string host = candidate.IdnHost.ToLowerInvariant();
        string path = candidate.AbsolutePath.ToLowerInvariant();
        if (path.EndsWith(".mp4", StringComparison.Ordinal)
            || path.EndsWith(".m3u8", StringComparison.Ordinal)
            || path.EndsWith(".mov", StringComparison.Ordinal)
            || path.EndsWith(".m4v", StringComparison.Ordinal))
        {
            uri = candidate;
            return true;
        }

        string[] supportedHosts =
        [
            "youtube.com",
            "youtu.be",
            "facebook.com",
            "fb.watch",
            "tiktok.com",
            "instagram.com",
            "vimeo.com",
            "twitch.tv",
            "dailymotion.com",
            "bilibili.com"
        ];
        foreach (string h in supportedHosts)
        {
            if (host == h || host.EndsWith("." + h, StringComparison.Ordinal))
            {
                uri = candidate;
                return true;
            }
        }
        return false;
    }

    public static bool IsAmbiguousOrNonSearchableMedia(string? title, string? artist, string? source)
    {
        string t = (title ?? "").Trim();
        if (t.Length < 4)
            return true;

        string lower = t.ToLowerInvariant();
        string artistLower = (artist ?? "").Trim().ToLowerInvariant();
        string sourceLower = (source ?? "").Trim().ToLowerInvariant();

        string[] genericExact =
        [
            "facebook", "watch", "facebook watch", "reels", "reel", "video", "videos",
            "tiktok", "instagram", "threads", "x", "twitter", "messenger",
            "home", "news feed", "bảng tin", "untitled", "chrome", "edge",
            "thorium", "firefox", "brave", "cốc cốc", "coc coc"
        ];
        foreach (string g in genericExact)
        {
            if (lower == g)
                return true;
        }

        string[] nonYouTubeSocialMarkers = ["facebook", "fb.watch", "tiktok", "instagram", "reels"];
        foreach (string m in nonYouTubeSocialMarkers)
        {
            if (lower.Contains(m, StringComparison.Ordinal) || artistLower.Contains(m, StringComparison.Ordinal))
                return true;
        }

        _ = sourceLower;
        return false;
    }

    public static bool TitlesHaveReasonableOverlap(string expectedTitle, string? resolvedTitle)
    {
        if (string.IsNullOrWhiteSpace(expectedTitle) || string.IsNullOrWhiteSpace(resolvedTitle))
            return false;

        string normExpected = NormalizeCompact(expectedTitle);
        string normResolved = NormalizeCompact(resolvedTitle);
        if (normExpected.Length >= 4 && (normResolved.Contains(normExpected, StringComparison.Ordinal) || normExpected.Contains(normResolved, StringComparison.Ordinal)))
            return true;

        var expectedTokens = TokenizeMeaningful(expectedTitle);
        var resolvedTokens = TokenizeMeaningful(resolvedTitle);
        if (expectedTokens.Count == 0 || resolvedTokens.Count == 0)
            return false;

        int matches = expectedTokens.Count(tok => resolvedTokens.Contains(tok));
        if (expectedTokens.Count <= 2)
            return matches >= 1;

        return (double)matches / expectedTokens.Count >= 0.35;
    }

    private static string NormalizeCompact(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static HashSet<string> TokenizeMeaningful(string text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = new StringBuilder();
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c))
            {
                current.Append(char.ToLowerInvariant(c));
            }
            else if (current.Length > 0)
            {
                AddToken(set, current.ToString());
                current.Clear();
            }
        }
        if (current.Length > 0)
            AddToken(set, current.ToString());
        return set;
    }

    private static void AddToken(HashSet<string> set, string token)
    {
        if (token.Length <= 1) return;
        if (token is "official" or "video" or "mv" or "hd" or "4k" or "lyrics" or "audio" or "full" or "youtube" or "shorts")
            return;
        set.Add(token);
    }

    private static string? TryReadClipboardText()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        const uint cfUnicodeText = 13;
        try
        {
            if (!NativeClipboard.IsClipboardFormatAvailable(cfUnicodeText))
                return null;
            if (!NativeClipboard.OpenClipboard(0))
                return null;
            try
            {
                nint handle = NativeClipboard.GetClipboardData(cfUnicodeText);
                if (handle == 0)
                    return null;
                nint ptr = NativeClipboard.GlobalLock(handle);
                if (ptr == 0)
                    return null;
                try
                {
                    return Marshal.PtrToStringUni(ptr);
                }
                finally
                {
                    NativeClipboard.GlobalUnlock(handle);
                }
            }
            finally
            {
                NativeClipboard.CloseClipboard();
            }
        }
        catch
        {
            return null;
        }
    }

    private static partial class NativeClipboard
    {
        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool IsClipboardFormatAvailable(uint format);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool OpenClipboard(nint hWndNewOwner);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool CloseClipboard();

        [LibraryImport("user32.dll")]
        internal static partial nint GetClipboardData(uint uFormat);

        [LibraryImport("kernel32.dll")]
        internal static partial nint GlobalLock(nint hMem);

        [LibraryImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool GlobalUnlock(nint hMem);
    }

    private async Task<object> SubmitMediaTaskAsync(MediaSubmissionRequest req, CancellationToken ct) => await SubmitMediaAsync(req, ct);

    public Task<CapabilityEvaluation> InspectCapabilitiesAsync(MediaSubmissionRequest request, CancellationToken ct) =>
        Router.EvaluateCapabilitiesAsync(request, ct);

    public Task<MediaSessionState> CancelMediaHandoffAsync(string? reason, CancellationToken ct) =>
        Router.CancelHandoffAsync(connection, reason, ct);

    public Task<MediaSessionState> ReturnToWindowsAsync(bool resumeWindows, CancellationToken ct) =>
        Router.ReturnToWindowsAsync(connection, resumeWindows, ct);

    public Task<MediaSessionState> SetFocusPolicyAsync(AudioFocusPolicy policy, CancellationToken ct) =>
        Router.SetFocusPolicyAsync(policy, connection, ct);

    public Task<object> MediaCommandAsync(string command, double seconds, string? qualityCap, bool? keepScreenAwake, string? target, CancellationToken ct) =>
        Router.DispatchMediaCommandAsync(command, seconds, qualityCap, keepScreenAwake, target, connection, ct);

    public async Task<MediaSnapshot?> GetCurrentWindowsMediaSnapshotAsync(CancellationToken ct)
    {
        try
        {
            var snap = await media.SnapshotAsync().ConfigureAwait(false);
            if (snap is not null) return snap;
            if (Spotify.IsAuthenticated)
            {
                var sp = await Spotify.GetPlaybackStateAsync(ct).ConfigureAwait(false);
                if (sp is not null)
                    return new MediaSnapshot("spotify.webapi", sp.Title, sp.Artist, sp.Album, sp.IsPlaying ? "Playing" : "Paused", sp.PositionSeconds, sp.DurationSeconds, true, null, true, true, true, true);
            }
        }
        catch { }
        return null;
    }

    public async Task<AudioControlState> SetAudioOutputModeAsync(AudioOutputMode mode, CancellationToken ct)
    {
        if (!Enum.IsDefined(mode)) throw new InvalidDataException("Invalid audio output mode");
        await audioControlGate.WaitAsync(ct);
        try
        {
            lock (stateGate)
            {
                audioOutputMode = mode;
                config.AudioOutputMode = mode;
            }
            SavePersistedAudioMode(audioModeConfigPath, mode);
            if (mode == AudioOutputMode.PhoneOnly)
                endpointAudio.EnsureMutedForPhoneOnly();
            else
                endpointAudio.RestoreMuteIfSaved();

            Router.SetAudioOutputMode(mode);
            var ac = CurrentAudioControlState();
            AudioControlChanged?.Invoke(ac);
            foreach (var p in peers.ReadyPeers())
            {
                try { await p.Connection.SendAsync(LogicalChannel.Control, Message.Create("audio.control.state", ac), ct); }
                catch { }
            }
            await PushAudioSyncConfigToActivePeerAsync(GetAudioSyncSnapshot(), ct).ConfigureAwait(false);
            return ac;
        }
        finally
        {
            audioControlGate.Release();
        }
    }

    public async Task<AudioControlState> SetVolumeAsync(float value, string? layer, CancellationToken ct)
    {
        if (!float.IsFinite(value) || value is < 0f or > 1f)
            throw new InvalidDataException("Volume must be between 0 and 1");
        float clamped = Math.Clamp(value, 0f, 1f);

        await audioControlGate.WaitAsync(ct);
        try
        {
            AudioOutputMode mode;
            lock (stateGate) mode = audioOutputMode;
            string targetLayer = layer is "pc" or "app" or "player"
                ? layer
                : ResolveActiveVolumeLayer("auto", mode, Router.CurrentState.Owner);
            lock (stateGate) preferredVolumeLayer = targetLayer;

            if (targetLayer == "pc")
            {
                endpointAudio.SetVolumeScalar(clamped);
            }
            else if (targetLayer == "app")
            {
                var c = connection;
                if (c != null)
                    await c.RequestAsync(LogicalChannel.Control, "audio.volume", global::BackThread.Transport.WireJson.Object(("value", clamped)), ct);
                lock (stateGate) phoneAppGain = clamped;
            }
            else
            {
                var c = connection;
                if (c != null)
                    await c.RequestAsync(LogicalChannel.Media, "media.volume.set", global::BackThread.Transport.WireJson.Object(("value", clamped)), ct);
                lock (stateGate) phonePlayerVolume = clamped;
            }

            await PushAudioControlStateAsync(connection, ct);
            return CurrentAudioControlState();
        }
        finally
        {
            audioControlGate.Release();
        }
    }

    public Task<string> RequestNotificationAccessAsync() => collector.RequestAccessAsync();
    public string NotificationAccessStatus() =>
        config.Transport == "localhost" && !config.CollectWindowsNotifications ? "Disabled" : collector.GetAccessStatus();
    public NotificationCollectorDiagnostics NotificationDiagnostics() => collector.GetDiagnostics(config.CollectWindowsNotifications);
    public NotificationPreview[] RecentNotificationPreviews() =>
        config.Transport == "localhost" || connection is null ? [] : notificationPreviews.Read();

    private void RegisterPeerInAudioSync(PeerSession peer)
    {
        bool isDesktop = peer.DeviceKind is "windows" or "macos";
        string routeName = isDesktop ? "Desktop" : (peer.Route == TransportRouteKind.Usb ? "USB" : "Wi-Fi");
        var profile = AdaptiveAudioProfile.ForRoute(peer.Route);
        AudioSync.RegisterOrUpdateDevice(
            peer.DeviceId,
            Devices.Get(peer.DeviceId)?.Name ?? (isDesktop ? "Desktop Peer" : "iPhone"),
            routeName,
            supportsSyncProtocol: true,
            isPcLocalOutput: false,
            hardwareOutputLatencyMs: isDesktop ? 24.0 : 18.0,
            receiverBufferLatencyMs: isDesktop ? 50.0 : profile.PrimeMs);
    }

    private void WakeAudioPeersForSurroundChange()
    {
        foreach (var peer in peers.ReadyPeers())
            peer.WakeAudio();
    }

    private void UpdateLocalSurroundRendererState()
    {
        bool surroundOn = Surround.IsEnabled;
        bool sourceIsRemote = surroundOn && !string.Equals(Surround.ActiveAudioSourceNodeId, SurroundAudioCoordinator.LocalSourceId, StringComparison.OrdinalIgnoreCase);

        if (OperatingSystem.IsWindows() && !config.FixtureAudio && sourceIsRemote)
        {
            localSurroundRenderer ??= new WasapiPcmRenderer();
            var localSpk = Surround.GetSpeaker(SurroundAudioCoordinator.LocalSpeakerId);
            if (localSpk is not null)
            {
                localSurroundRenderer.SetSpatialRole(SpatialSpeakerRoleExtensions.Parse(localSpk.Role));
                localSurroundRenderer.SetGain(localSpk.Gain, localSpk.Muted);
                double addMs = (AudioSync.GetSnapshot().Devices
                    .FirstOrDefault(d => string.Equals(d.DeviceId, SurroundAudioCoordinator.LocalSpeakerId, StringComparison.OrdinalIgnoreCase))
                    ?.AppliedAdditionalDelayMs) ?? 0.0;
                localSurroundRenderer.SetSyncAdditionalDelayMs((int)Math.Round(addMs), AudioSync.IsEnabled);
            }
            localSurroundRenderer.Start();
        }
        else
        {
            localSurroundRenderer?.Stop();
        }
    }

    public SurroundStatusSnapshot GetSurroundStatusSnapshot()
    {
        var ep = endpointAudio.GetState();
        Surround.RegisterOrUpdateSpeaker(
            SurroundAudioCoordinator.LocalSpeakerId,
            ep.DeviceName ?? Environment.MachineName,
            "windows",
            "PC",
            isLocalPc: true,
            canBeAudioSource: true,
            online: true);
        foreach (var peer in peers.ReadyPeers())
        {
            Surround.RegisterOrUpdateSpeaker(
                peer.DeviceId,
                Devices.Get(peer.DeviceId)?.Name ?? peer.DeviceId,
                peer.DeviceKind,
                peer.Route == TransportRouteKind.Usb ? "USB" : "Wi-Fi",
                isLocalPc: false,
                canBeAudioSource: peer.DeviceKind is "windows" or "macos",
                online: true);
        }
        return Surround.GetSnapshot(GetAudioSyncSnapshot());
    }

    public async Task<SurroundStatusSnapshot> SetSurroundAsync(SurroundSetRequest req, CancellationToken ct)
    {
        _ = GetSurroundStatusSnapshot();
        if (req.Enabled is bool en)
        {
            Surround.SetEnabled(en);
            if (en && !AudioSync.IsEnabled)
            {
                _ = AudioSync.SetEnabled(true);
                SaveAudioSyncConfig(audioSyncConfigPath, AudioSync.Config);
            }
            else if (!en && AudioSync.IsEnabled)
            {
                _ = AudioSync.SetEnabled(false);
                SaveAudioSyncConfig(audioSyncConfigPath, AudioSync.Config);
            }
        }
        if (req.AudioSourceNodeId is not null)
            Surround.SetAudioSource(req.AudioSourceNodeId);

        bool remoteSource = Surround.IsEnabled && !string.Equals(Surround.ActiveAudioSourceNodeId, SurroundAudioCoordinator.LocalSourceId, StringComparison.OrdinalIgnoreCase);
        if (AudioSync.Config.PcDelayCapable != remoteSource)
            _ = AudioSync.UpdateConfig(AudioSync.Config with { PcDelayCapable = remoteSource });

        UpdateLocalSurroundRendererState();
        WakeAudioPeersForSurroundChange();

        var syncSnap = GetAudioSyncSnapshot();
        foreach (var peer in peers.ReadyPeers())
        {
            await PushAudioSyncConfigToPeerAsync(peer, syncSnap, ct).ConfigureAwait(false);
            if (peer.SupportsSurround)
                await PushSurroundConfigToPeerAsync(peer, Surround.IsEnabled, ct).ConfigureAwait(false);
            if (peer.DeviceKind is "windows" or "macos")
                await PushAudioSourceSelectToPeerAsync(peer, ct).ConfigureAwait(false);
        }

        return Surround.GetSnapshot(syncSnap);
    }

    public async Task<SurroundStatusSnapshot> UpdateSurroundSpeakerAsync(SurroundSpeakerUpdateRequest req, CancellationToken ct)
    {
        _ = GetSurroundStatusSnapshot();
        Surround.UpdateSpeaker(req);

        var spk = Surround.GetSpeaker(req.NodeId);
        if (req.DelayOffsetMs is double trimMs && spk is not null)
            _ = AudioSync.SetManualCalibration(req.NodeId, spk.Route, trimMs);

        UpdateLocalSurroundRendererState();
        var syncSnap = GetAudioSyncSnapshot();

        foreach (var peer in peers.ReadyPeers())
        {
            if (string.Equals(peer.DeviceId, req.NodeId, StringComparison.OrdinalIgnoreCase) && peer.SupportsSurround)
                await PushSurroundConfigToPeerAsync(peer, Surround.IsEnabled, ct).ConfigureAwait(false);
            await PushAudioSyncConfigToPeerAsync(peer, syncSnap, ct).ConfigureAwait(false);
        }

        return Surround.GetSnapshot(syncSnap);
    }

    public async Task<SurroundStatusSnapshot> ApplySurroundPresetAsync(string preset, CancellationToken ct)
    {
        _ = GetSurroundStatusSnapshot();
        Surround.ApplyPreset(preset);
        UpdateLocalSurroundRendererState();
        var syncSnap = GetAudioSyncSnapshot();
        foreach (var peer in peers.ReadyPeers())
        {
            if (peer.SupportsSurround)
                await PushSurroundConfigToPeerAsync(peer, Surround.IsEnabled, ct).ConfigureAwait(false);
            await PushAudioSyncConfigToPeerAsync(peer, syncSnap, ct).ConfigureAwait(false);
        }
        return Surround.GetSnapshot(syncSnap);
    }

    public SurroundStatusSnapshot StartSurroundTestSweep(string? singleNodeId)
    {
        var snap = GetSurroundStatusSnapshot();
        if (Interlocked.CompareExchange(ref surroundSweepActive, 1, 0) != 0)
            return snap;

        var order = !string.IsNullOrWhiteSpace(singleNodeId)
            ? snap.Speakers.Where(s => string.Equals(s.NodeId, singleNodeId, StringComparison.OrdinalIgnoreCase) && s.Online).ToArray()
            : Surround.BuildSweepOrder(GetAudioSyncSnapshot());

        if (order.Length == 0)
        {
            Volatile.Write(ref surroundSweepActive, 0);
            return snap;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var speaker in order)
                {
                    Surround.SetSweepState(true, speaker.NodeId);
                    var role = SpatialSpeakerRoleExtensions.Parse(speaker.Role);
                    int freqHz = role.DefaultTingFreqHz();
                    if (speaker.IsLocalPc)
                    {
                        PlayLocalSurroundTing(freqHz, 350);
                    }
                    else
                    {
                        var peer = peers.ReadyPeers().FirstOrDefault(p => string.Equals(p.DeviceId, speaker.NodeId, StringComparison.OrdinalIgnoreCase));
                        if (peer is not null && peer.SupportsSurround)
                        {
                            try
                            {
                                await peer.Connection.RequestAsync(LogicalChannel.Control, "audio.surround.test",
                                    WireJson.Object(("freqHz", freqHz), ("durationMs", 350)), peer.Token, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                            }
                            catch { }
                        }
                    }
                    await Task.Delay(700).ConfigureAwait(false);
                }
            }
            finally
            {
                Surround.SetSweepState(false, null);
                Volatile.Write(ref surroundSweepActive, 0);
            }
        });

        return Surround.GetSnapshot(GetAudioSyncSnapshot());
    }

    private void PlayLocalSurroundTing(int freqHz, int durationMs)
    {
        if (!OperatingSystem.IsWindows() || config.FixtureAudio)
            return;

        bool wasRunning = localSurroundRenderer is { IsRunning: true };
        localSurroundRenderer ??= new WasapiPcmRenderer();
        localSurroundRenderer.Start();
        localSurroundRenderer.PlayTing(freqHz, durationMs);
        if (!wasRunning)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(durationMs + 250).ConfigureAwait(false);
                UpdateLocalSurroundRendererState();
            });
        }
    }

    private async Task PushSurroundConfigToPeerAsync(PeerSession peer, bool surroundEnabled, CancellationToken ct)
    {
        var spk = Surround.GetSpeaker(peer.DeviceId);
        string role = surroundEnabled && spk is not null ? spk.Role : "stereo";
        float gain = surroundEnabled && spk is not null ? spk.Gain : 1.0f;
        bool muted = surroundEnabled && spk is not null && spk.Muted;
        var syncSnap = GetAudioSyncSnapshot();
        var syncDev = syncSnap.Devices.FirstOrDefault(d => string.Equals(d.DeviceId, peer.DeviceId, StringComparison.OrdinalIgnoreCase));
        int delayMs = (syncSnap.Enabled && syncDev is not null) ? (int)Math.Round(syncDev.AppliedAdditionalDelayMs) : 0;

        try
        {
            await peer.Connection.RequestAsync(LogicalChannel.Control, "audio.surround.config", global::BackThread.Transport.WireJson.Object(
                ("role", role),
                ("gain", gain),
                ("muted", muted),
                ("syncEnabled", syncSnap.Enabled),
                ("additionalDelayMs", delayMs)), ct, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch { }
    }

    private async Task PushAudioSourceSelectToPeerAsync(PeerSession peer, CancellationToken ct)
    {
        bool selected = Surround.IsEnabled && string.Equals(peer.DeviceId, Surround.ActiveAudioSourceNodeId, StringComparison.OrdinalIgnoreCase);
        try
        {
            await peer.Connection.RequestAsync(LogicalChannel.Control, "audio.source.select",
                global::BackThread.Transport.WireJson.Object(("enabled", selected)), ct, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch { }
    }

    public AudioSyncSnapshot GetAudioSyncSnapshot()
    {
        var ep = endpointAudio.GetState();
        AudioOutputMode mode;
        lock (stateGate) mode = audioOutputMode;

        bool remoteSourceActive = Surround.IsEnabled &&
            !string.Equals(Surround.ActiveAudioSourceNodeId, SurroundAudioCoordinator.LocalSourceId, StringComparison.OrdinalIgnoreCase);

        if (mode != AudioOutputMode.PhoneOnly || remoteSourceActive)
        {
            AudioSync.RegisterOrUpdateDevice(
                "windows-pc-local",
                ep.DeviceName ?? "Windows Speakers",
                "PC",
                supportsSyncProtocol: true,
                isPcLocalOutput: true,
                hardwareOutputLatencyMs: remoteSourceActive && localSurroundRenderer is not null ? localSurroundRenderer.HardwareOutputLatencyMs : 25.0,
                receiverBufferLatencyMs: remoteSourceActive ? 50.0 : 0.0);
        }
        else
        {
            AudioSync.RemoveDevice("windows-pc-local");
        }

        foreach (var peer in peers.ReadyPeers())
            RegisterPeerInAudioSync(peer);

        return AudioSync.GetSnapshot();
    }

    public async Task<AudioSyncSnapshot> SetAudioSyncEnabledAsync(bool enabled, CancellationToken ct)
    {
        _ = GetAudioSyncSnapshot();
        var snap = AudioSync.SetEnabled(enabled);
        SaveAudioSyncConfig(audioSyncConfigPath, AudioSync.Config);
        await PushAudioSyncConfigToActivePeerAsync(snap, ct).ConfigureAwait(false);
        return snap;
    }

    public async Task<AudioSyncSnapshot> SetAudioSyncCalibrationAsync(string deviceId, string route, double offsetMs, CancellationToken ct)
    {
        _ = GetAudioSyncSnapshot();
        var snap = AudioSync.SetManualCalibration(deviceId, route, offsetMs);
        SaveAudioSyncConfig(audioSyncConfigPath, AudioSync.Config);
        await PushAudioSyncConfigToActivePeerAsync(snap, ct).ConfigureAwait(false);
        return snap;
    }

    public void StartSyncCalibrationBeep()
    {
        if (Interlocked.CompareExchange(ref syncBeepActive, 1, 0) != 0)
            return;
        _ = Task.Run(() =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                LoopbackBridge.PlaySyncCalibrationClicks(cts.Token);
            }
            catch (Exception ex)
            {
                Log?.Invoke("Sync calibration click skipped: " + ex.Message);
            }
            finally
            {
                Volatile.Write(ref syncBeepActive, 0);
            }
        });
    }

    private async Task PushAudioSyncConfigToPeerAsync(PeerSession peer, AudioSyncSnapshot snap, CancellationToken ct)
    {
        var dev = snap.Devices.FirstOrDefault(d => !d.IsPcLocalOutput && string.Equals(d.DeviceId, peer.DeviceId, StringComparison.OrdinalIgnoreCase));
        int delayMs = (snap.Enabled && dev is not null) ? (int)Math.Round(dev.AppliedAdditionalDelayMs) : 0;
        try
        {
            await peer.Connection.RequestAsync(LogicalChannel.Control, "audio.sync.config", global::BackThread.Transport.WireJson.Object(
                ("enabled", snap.Enabled),
                ("additionalDelayMs", delayMs)), ct).ConfigureAwait(false);
        }
        catch { }
    }

    private async Task PushAudioSyncConfigToActivePeerAsync(AudioSyncSnapshot snap, CancellationToken ct)
    {
        var ready = peers.ReadyPeers();
        if (ready.Length == 0)
        {
            var conn = connection;
            if (conn is null) return;
            var route = ActiveRoute.Snapshot;
            var dev = snap.Devices.FirstOrDefault(d => !d.IsPcLocalOutput && (route.ActiveDeviceId is null || string.Equals(d.DeviceId, route.ActiveDeviceId, StringComparison.OrdinalIgnoreCase)));
            int delayMs = (snap.Enabled && dev is not null) ? (int)Math.Round(dev.AppliedAdditionalDelayMs) : 0;
            try
            {
                await conn.RequestAsync(LogicalChannel.Control, "audio.sync.config", global::BackThread.Transport.WireJson.Object(
                    ("enabled", snap.Enabled),
                    ("additionalDelayMs", delayMs)), ct).ConfigureAwait(false);
            }
            catch { }
            return;
        }

        foreach (var peer in ready)
            await PushAudioSyncConfigToPeerAsync(peer, snap, ct).ConfigureAwait(false);
    }

    private static AudioOutputMode? LoadPersistedAudioMode(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                string raw = File.ReadAllText(path).Trim().Trim('"');
                if (Enum.TryParse<AudioOutputMode>(raw, ignoreCase: true, out var mode) && Enum.IsDefined(mode))
                    return mode;
            }
        }
        catch { }
        return null;
    }

    private static void SavePersistedAudioMode(string path, AudioOutputMode mode)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, mode.ToString());
        }
        catch { }
    }

    private static AudioSyncConfig LoadAudioSyncConfig(string path)
    {
        try
        {
            if (File.Exists(path))
                return WireJson.Read<AudioSyncConfig>(File.ReadAllText(path)) ?? new AudioSyncConfig();
        }
        catch { }
        return new AudioSyncConfig();
    }

    private static void SaveAudioSyncConfig(string path, AudioSyncConfig cfg)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, WireJson.String(cfg));
        }
        catch { }
    }

    private bool ExecuteCompanionDeckAction(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return false;

        string norm = command.Trim().ToLowerInvariant();
        bool allowOs = OperatingSystem.IsWindows() &&
                       !string.Equals(config.Transport, "localhost", StringComparison.OrdinalIgnoreCase);

        switch (norm)
        {
            case "deck:media_toggle":
            case "media.toggle":
                _ = ExecuteCommandDirectAsync("toggle", 0, null, CancellationToken.None);
                return true;
            case "deck:media_next":
                _ = ExecuteCommandDirectAsync("next", 0, null, CancellationToken.None);
                return true;
            case "deck:media_prev":
                _ = ExecuteCommandDirectAsync("previous", 0, null, CancellationToken.None);
                return true;
            case "deck:video_offload":
                _ = ExecuteCommandDirectAsync("pause", 0, null, CancellationToken.None);
                return true;
            case "deck:video_return":
                _ = ExecuteCommandDirectAsync("play", 0, null, CancellationToken.None);
                return true;
            case "lock":
            case "deck:lock":
                if (allowOs) _ = LockWorkStation();
                return true;
            case "deck:mic_mute":
            case "deck:meeting_mic":
                if (allowOs) _ = WindowsEndpointAudio.ToggleDefaultMicrophoneMute();
                return true;
        }

        ushort[] keys = norm switch
        {
            "build" or "deck:vs_build" => [0x11, 0x10, 0x42],
            "terminal" or "deck:vs_terminal" => [0x11, 0xC0],
            "deck:vs_run" => [0x74],
            "deck:vs_format" => [0x10, 0x12, 0x46],
            "deck:vs_comment" => [0x11, 0xBF],
            "deck:vs_search" => [0x11, 0x10, 0x46],
            "deck:undo" => [0x11, 0x5A],
            "deck:redo" => [0x11, 0x59],
            "deck:creative_fit" => [0x11, 0x30],
            "deck:creative_export" => [0x11, 0x10, 0x45],
            "deck:creative_dial_up" => [0xDD],
            "deck:creative_dial_down" => [0xDB],
            "deck:screenshot" => [0x5B, 0x10, 0x53],
            "deck:browser_back10" => [0x4A],
            "deck:browser_fwd10" => [0x4C],
            "deck:browser_newtab" => [0x11, 0x54],
            "deck:browser_closetab" => [0x11, 0x57],
            "deck:audio_mute" => [0xAD],
            "deck:meeting_cam" => [0x12, 0x56],    // Alt+V
            "deck:meeting_hand" => [0x12, 0x59],   // Alt+Y
            "deck:meeting_share" => [0x12, 0x53],  // Alt+S
            "deck:meeting_leave" => [0x12, 0x51],  // Alt+Q
            _ => []
        };
        if (keys.Length == 0)
            return false;

        if (allowOs)
            SendHotkeyChord(keys);
        return true;
    }

    private static unsafe void SendHotkeyChord(ushort[] keys)
    {
        if (keys.Length == 0) return;
        Span<CompanionInput> inputs = stackalloc CompanionInput[keys.Length * 2];
        int idx = 0;
        foreach (ushort vk in keys)
        {
            inputs[idx++] = new CompanionInput
            {
                Type = 1,
                Data = new CompanionInputUnion
                {
                    Keyboard = new CompanionKeybdInput { WVk = vk, DwFlags = 0 }
                }
            };
        }
        for (int i = keys.Length - 1; i >= 0; i--)
        {
            inputs[idx++] = new CompanionInput
            {
                Type = 1,
                Data = new CompanionInputUnion
                {
                    Keyboard = new CompanionKeybdInput { WVk = keys[i], DwFlags = 0x0002 }
                }
            };
        }
        fixed (CompanionInput* ptr = inputs)
            _ = SendInput((uint)inputs.Length, ptr, sizeof(CompanionInput));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompanionMouseInput { public int Dx; public int Dy; public uint MouseData; public uint DwFlags; public uint Time; public nuint DwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompanionKeybdInput { public ushort WVk; public ushort WScan; public uint DwFlags; public uint Time; public nuint DwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompanionHardwareInput { public uint UMsg; public ushort WParamL; public ushort WParamH; }

    [StructLayout(LayoutKind.Explicit)]
    private struct CompanionInputUnion
    {
        [FieldOffset(0)] public CompanionMouseInput Mouse;
        [FieldOffset(0)] public CompanionKeybdInput Keyboard;
        [FieldOffset(0)] public CompanionHardwareInput Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompanionInput
    {
        public uint Type;
        public CompanionInputUnion Data;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LockWorkStation();

    [LibraryImport("user32.dll", SetLastError = true)]
    private static unsafe partial uint SendInput(uint cInputs, CompanionInput* pInputs, int cbSize);

    private async Task DrainCronAlertsForPeerAsync(string deviceId, string deviceName, CancellationToken ct)
    {
        try
        {
            await Task.Delay(1500, ct).ConfigureAwait(false);
            _ = await DrainCronAlertsAndNotifyAsync(deviceId, deviceName, ct).ConfigureAwait(false);
        }
        catch { }
    }

    public async Task<CronAlertsDrainResult> DrainCronAlertsAndNotifyAsync(string deviceId, string deviceName, CancellationToken ct)
    {
        var drained = await Cron.DrainPeerAlertsAsync(ct).ConfigureAwait(false);
        if (!drained.Drained || drained.Alerts.Length == 0)
            return drained;

        foreach (var alert in drained.Alerts)
        {
            string title = alert.ExitCode == 0
                ? $"iPhone Cron xong: {alert.JobName}"
                : $"iPhone Cron lỗi ({alert.ExitCode}): {alert.JobName}";
            string body = string.IsNullOrWhiteSpace(alert.Summary)
                ? $"Thiết bị {deviceName} hoàn tất lúc {alert.FinishedAtUtc}"
                : $"{alert.Summary} ({deviceName})";

            var evt = new CompanionEvent(
                Id: "cron-" + Guid.NewGuid().ToString("N")[..10],
                Source: "iphone.cron",
                Title: title,
                Body: body,
                Priority: alert.ExitCode == 0 ? 1 : 2,
                ExpiresUtc: DateTimeOffset.UtcNow.AddHours(6),
                Sensitive: false,
                AppName: "BackThread Cron",
                CreatedUtc: DateTimeOffset.UtcNow,
                OriginDeviceId: deviceId);

            if (events.Accept(evt) is { } accepted)
                notificationPreviews.Add(accepted);

            if (OmniPush.IsEnabled && !string.Equals(config.Transport, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    await OmniPush.SendAlertAsync(
                        appId: "app.backthread.companion",
                        appName: "BackThread Cron",
                        title: title,
                        body: body,
                        category: "backthread.cron",
                        ct: ct).ConfigureAwait(false);
                }
                catch { }
            }
        }
        Log?.Invoke($"Drained {drained.Alerts.Length} cron alert(s) from {deviceName}");
        return drained;
    }

    public void Dispose()
    {
        Gestures.Dispose();
        Senses.DisposeAsync().GetAwaiter().GetResult();
        media.Changed -= SignalMediaChanged;
        SafeRestorePcMute();
        endpointAudio.Dispose();
        (telemetryProvider as IDisposable)?.Dispose();
        media.Dispose();
        gpuMonitor.Dispose();
        ChargeGuard.Dispose();
        DevMonitor.Dispose();
        OmniPush.Dispose();
        Companion.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Mesh.DisposeAsync().AsTask().GetAwaiter().GetResult();
        localSurroundRenderer?.Dispose();
        lanCert?.Dispose();
        peers.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Router.Dispose();
        StreamResolver.Dispose();
        Spotify.Dispose();
        actions.Dispose();
        bufferedRequests.Dispose();
        audioControlGate.Dispose();
        mediaChangedSignal.Dispose();
    }
}
