using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BackThread.Desktop;
using BackThread.Audio;
using BackThread.Host;
using BackThread.Host.Companion;
using BackThread.Host.Cron;
using BackThread.Host.Mesh;
using BackThread.Host.StreamDeck;
using BackThread.Media;
using BackThread.Transport;
using BackThread.Worker;
using LopitanCore.Abstractions;
using LopitanCore.Engine;
using LopitanCore.Ipc;
using NativeShellKit.Abstractions.Identity;

namespace BackThread.Daemon;

/// <summary>
/// Exposes <see cref="HostRuntime"/> to the on-demand WinUI dashboard over the
/// HMAC-authenticated LopitanCore Named Pipe (protocol 2.0). Every operation is explicitly allowlisted and
/// every payload field is validated; there is no generic "invoke"/"exec" operation.
/// </summary>
public sealed class DaemonIpcHost : IAsyncDisposable
{
    /// <summary>Raw JSON response budget; the signed envelope (with JSON string escaping) must stay under 64 KiB.</summary>
    public const int MaxResponseJsonBytes = 52 * 1024;

    public static readonly JsonSerializerOptions Json = WireJson.Named;

    private readonly NamedPipeTaskHost server;
    private readonly NamedPipeTaskHost? canonicalServer;
    private readonly ResourceOwner resource = new(ControlPipe.Resource, 8, 16, TimeSpan.FromMinutes(2));
    private readonly Dictionary<string, Func<JsonElement, CancellationToken, Task<object?>>> operations = new(StringComparer.Ordinal);
    private readonly HostRuntime runtime;
    private readonly NotificationPreviewBuffer? isolatedPreviews;
    private readonly bool senseFixture;
    private readonly DaemonLog log;
    private readonly Action onShutdownRequested;
    private readonly DateTimeOffset startedUtc = DateTimeOffset.UtcNow;

    public DaemonIpcHost(
        AppIdentity identity,
        LopitanWireAuthenticator auth,
        HostRuntime runtime,
        DaemonLog log,
        Action onShutdownRequested,
        string? pipeNameOverride = null,
        NotificationPreviewBuffer? isolatedPreviews = null,
        bool serveCanonical = false,
        bool senseFixture = false)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(auth);
        this.runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        this.onShutdownRequested = onShutdownRequested ?? throw new ArgumentNullException(nameof(onShutdownRequested));
        this.isolatedPreviews = isolatedPreviews;
        this.senseFixture = senseFixture;
        var coordinator = new LopitanCoordinator();
        coordinator.RegisterResourceOwner(resource);
        RegisterOperations();
        coordinator.RegisterExecutor(new ControlExecutor(this));
        server = new NamedPipeTaskHost(pipeNameOverride ?? ControlPipe.GetName(identity), coordinator, identity.AppId,
            codec: new PooledFrameCodec(128 * 1024), currentUserOnly: true, authenticator: auth);
        if (serveCanonical)
            canonicalServer = new NamedPipeTaskHost(EcosystemWireProtocol.GetCurrentUserV2PipeName(identity.AppId),
                coordinator, identity.AppId, codec: new PooledFrameCodec(128 * 1024), currentUserOnly: true, authenticator: auth);
    }

    public string PipeName => server.PipeName;
    public IReadOnlyCollection<string> AllowedOperations => operations.Keys;

    public void Start()
    {
        server.Start();
        canonicalServer?.Start();
    }

    public async ValueTask DisposeAsync()
    {
        if (canonicalServer is not null)
            await canonicalServer.DisposeAsync().ConfigureAwait(false);
        await server.DisposeAsync().ConfigureAwait(false);
        await resource.DisposeAsync().ConfigureAwait(false);
    }

    private void RegisterOperations()
    {
        Register(InterAppOperations.GestureSnapshotQuery, (_, _) =>
            Done(JsonSerializer.SerializeToElement(runtime.Gestures.Snapshot(), CognitiveJsonContext.Default.GestureSnapshot)));
        Register(InterAppOperations.SenseSnapshotQuery, (_, _) =>
        {
            SenseSignal[] signals = runtime.Senses.Snapshot();
            if (signals.Any(signal => SensePrivacyGuard.Validate(signal) != SensePrivacyResult.Accepted))
                throw new SensePrivacyException();
            return Done(JsonSerializer.SerializeToElement(signals, WorldSensesJsonContext.Default.SenseSignalArray));
        });
        Register(InterAppOperations.SenseCapabilitiesQuery, (_, _) =>
            Done(JsonSerializer.SerializeToElement(runtime.Senses.Snapshot().Select(signal => new SenseCapabilityDescriptor(
                signal.SourceAppId, signal.Kind, signal.PrivacyClass, signal.Availability)).ToArray(),
                WorldSensesJsonContext.Default.SenseCapabilityDescriptorArray)));
        if (senseFixture)
            Register(InterAppOperations.SenseSignalPublish, (payload, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                if (SensePrivacyGuard.TryRead(Encoding.UTF8.GetBytes(payload.GetRawText()), out _) != SensePrivacyResult.Accepted)
                    throw new SensePrivacyException();
                return Done(WireJson.Object(("validated", true)));
            });
        Register(DaemonOperations.StatusGet, (_, _) => Done(runtime.Status));
        Register(DaemonOperations.TelemetryGet, (_, _) => Done(runtime.LatestTelemetry));
        Register(DaemonOperations.LanStatus, (_, _) => Done(runtime.LanStatus));
        Register(DaemonOperations.LanPairStart, (_, _) => Done(StartPairing()));
        Register(DaemonOperations.LanDevicesList, (_, _) => Done(global::BackThread.Transport.WireJson.Object(("devices", runtime.ListDevices()))));
        Register(DaemonOperations.LanDevicesRevoke, async (p, ct) =>
        {
            string id = RequireString(p, "deviceId", 128);
            bool revoked = await runtime.RevokeDeviceAsync(id, ct).ConfigureAwait(false);
            return global::BackThread.Transport.WireJson.Object(("deviceId", id), ("revoked", revoked));
        });
        Register(DaemonOperations.LanDevicesRemove, async (p, ct) =>
        {
            string id = RequireString(p, "deviceId", 128);
            bool removed = await runtime.RemoveDeviceAsync(id, ct).ConfigureAwait(false);
            return global::BackThread.Transport.WireJson.Object(("deviceId", id), ("removed", removed));
        });

        Register(DaemonOperations.PeersList, (_, _) => Done(runtime.ListPeers()));
        Register(DaemonOperations.PeersSelect, (p, _) =>
            Done(runtime.SelectPeer(ReadPeerPayload<PeerTarget>(p))));
        Register(DaemonOperations.PeersLeaseStatus, (p, _) =>
            Done(runtime.GetPeerLeaseStatus(ReadPeerPayload<PeerTarget>(p))));
        Register(DaemonOperations.PeersAudioGainSet, async (p, ct) =>
        {
            if (!p.TryGetProperty("gain", out var value) || value.ValueKind != JsonValueKind.Number)
                throw new InvalidDataException("gain is required.");
            var request = ReadPeerPayload<PeerGainRequest>(p);
            return await runtime.SetPeerMixerAsync(new(request.PeerId, request.Generation), request.Gain, null, ct);
        });
        Register(DaemonOperations.PeersAudioMuteSet, async (p, ct) =>
        {
            var request = ReadPeerPayload<PeerMuteRequest>(p);
            if (request.Muted is not bool muted)
                throw new InvalidDataException("muted is required.");
            return await runtime.SetPeerMixerAsync(new(request.PeerId, request.Generation), null, muted, ct);
        });

        Register(DaemonOperations.DeckState, (_, _) => Done(global::BackThread.Transport.WireJson.Object(
            ("config", runtime.StreamDeck.GetConfig()),
            ("catalog", StreamDeckService.ActionCatalog))));
        Register(DaemonOperations.DeckSave, (p, _) =>
        {
            var cfg = WireJson.Read<StreamDeckConfig>(p, Json)
                ?? throw new InvalidDataException("Invalid Stream Deck configuration payload");
            return Done(global::BackThread.Transport.WireJson.Object(("config", runtime.StreamDeck.SaveConfig(cfg))));
        });
        Register(DaemonOperations.DeckInvoke, async (p, ct) =>
        {
            string tileId = RequireString(p, "tileId", 128);
            return await runtime.StreamDeck.ExecuteTileAsync(tileId, runtime, runtime.OnOpenDashboardPageRequested, ct).ConfigureAwait(false);
        });
        Register(DaemonOperations.DeckProfileSet, (p, _) =>
        {
            string profileId = RequireString(p, "profileId", 128);
            return Done(global::BackThread.Transport.WireJson.Object(("config", runtime.StreamDeck.SetActiveProfile(profileId))));
        });
        Register(DaemonOperations.DeckPresetApply, async (p, ct) =>
        {
            string presetId = RequireString(p, "presetId", 64);
            bool replaceActive = OptionalBool(p, "replaceActive") ?? false;
            if (presetId is "media" or "everyday" or "companion")
                return WireJson.Object(("config", runtime.StreamDeck.ApplyPreset(presetId, replaceActive)));
            string path = Path.Combine(AppContext.BaseDirectory, "packs", "streamdeck-presets.v1.json");
            var validation = await new NativeShellKit.Core.Modules.Tier1PackCatalog(DaemonContract.AppId, new Version(1, 1, 2))
                .LoadAsync(path, ct);
            if (validation.Pack is not { PackId: "backthread.streamdeck.presets" } pack)
                throw new InvalidDataException("The Stream Deck pack did not validate.");
            var item = pack.Items.SingleOrDefault(candidate => candidate.GetProperty("id").GetString() == presetId);
            if (item.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Unknown Stream Deck preset.");
            var tiles = item.GetProperty("actions").EnumerateArray().Select((action, index) =>
            {
                string actionId = action.GetString() ?? "";
                var descriptor = BackThread.Host.StreamDeck.StreamDeckService.ActionCatalog.SingleOrDefault(candidate =>
                    candidate.ActionType == actionId) ?? throw new InvalidDataException("Unknown Stream Deck action.");
                return new StreamDeckTile
                {
                    Id = presetId + "-" + index, Row = index / 4, Column = index % 4, Title = descriptor.DisplayName,
                    IconGlyph = descriptor.DefaultGlyph, ActionType = actionId,
                    Parameters = actionId == "app.open.page" ? new() { ["page"] = "overview" } : new()
                };
            }).ToList();
            var profile = new StreamDeckProfile
            {
                Id = presetId, Name = item.GetProperty("title").GetString() ?? presetId, Columns = 4, Rows = 3,
                Pages = [new StreamDeckPage { Id = presetId + "-page", Title = "Presets", Tiles = tiles }]
            };
            return WireJson.Object(("config", runtime.StreamDeck.ApplyPreset(profile, replaceActive)));
        });

        Register(DaemonOperations.AudioState, (_, _) => Done(runtime.CurrentAudioControlState()));
        Register(DaemonOperations.AudioModeSet, async (p, ct) =>
        {
            var mode = RequireEnum<AudioOutputMode>(p, "mode");
            return await runtime.SetAudioOutputModeAsync(mode, ct).ConfigureAwait(false);
        });
        Register(DaemonOperations.AudioVolumeSet, async (p, ct) =>
        {
            float value = RequireUnitFloat(p, "value");
            string? layer = OptionalString(p, "layer", 16);
            if (layer is not (null or "auto" or "pc" or "app" or "player"))
                throw new InvalidDataException("layer must be auto, pc, app, or player");
            return await runtime.SetVolumeAsync(value, layer, ct).ConfigureAwait(false);
        });
        Register(DaemonOperations.AudioMixerList, (_, _) => Done(global::BackThread.Transport.WireJson.Object(("sessions", runtime.ListPerAppAudio()))));
        Register(DaemonOperations.AudioMixerSet, (p, _) =>
        {
            int pid = RequireInt(p, "processId", 1, int.MaxValue);
            float? volume = p.TryGetProperty("volume", out var v) && v.ValueKind == JsonValueKind.Number ? RequireUnitFloat(p, "volume") : null;
            bool? muted = OptionalBool(p, "muted");
            var updated = runtime.SetPerAppAudio(pid, volume, muted) ?? throw new InvalidDataException("Audio session not found");
            return Done(updated);
        });
        Register(DaemonOperations.AudioSyncStatus, (_, _) => Done(runtime.GetAudioSyncSnapshot()));
        Register(DaemonOperations.AudioSyncSet, async (p, ct) =>
        {
            bool enabled = OptionalBool(p, "enabled") ?? false;
            return await runtime.SetAudioSyncEnabledAsync(enabled, ct).ConfigureAwait(false);
        });
        Register(DaemonOperations.AudioSyncCalibrate, async (p, ct) =>
        {
            string deviceId = OptionalString(p, "deviceId", 128) ?? throw new InvalidDataException("deviceId is required");
            string route = OptionalString(p, "route", 32) ?? "Wi-Fi";
            double offsetMs = p.TryGetProperty("offsetMs", out var oEl) && oEl.ValueKind == JsonValueKind.Number ? oEl.GetDouble() : 0.0;
            return await runtime.SetAudioSyncCalibrationAsync(deviceId, route, offsetMs, ct).ConfigureAwait(false);
        });
        Register(DaemonOperations.AudioSyncBeep, (_, ct) =>
        {
            runtime.StartSyncCalibrationBeep();
            return Done(WireJson.Object(("started", true)));
        });
        Register(DaemonOperations.AudioSurroundStatus, (_, _) => Done(runtime.GetSurroundStatusSnapshot()));
        Register(DaemonOperations.AudioSurroundSet, async (p, ct) =>
        {
            var req = WireJson.Read<SurroundSetRequest>(p, Json)
                ?? throw new InvalidDataException("Invalid surround settings payload");
            return await runtime.SetSurroundAsync(req, ct).ConfigureAwait(false);
        });
        Register(DaemonOperations.AudioSurroundSpeakerSet, async (p, ct) =>
        {
            var req = WireJson.Read<SurroundSpeakerUpdateRequest>(p, Json)
                ?? throw new InvalidDataException("Invalid surround speaker payload");
            return await runtime.UpdateSurroundSpeakerAsync(req, ct).ConfigureAwait(false);
        });
        Register(DaemonOperations.AudioSurroundPresetApply, async (p, ct) =>
        {
            var req = WireJson.Read<SurroundPresetRequest>(p, Json)
                ?? throw new InvalidDataException("Invalid surround preset payload");
            return await runtime.ApplySurroundPresetAsync(req.Preset, ct).ConfigureAwait(false);
        });
        Register(DaemonOperations.AudioSurroundTestSweep, (p, _) =>
        {
            string? nodeId = OptionalString(p, "nodeId", 128);
            return Done(runtime.StartSurroundTestSweep(nodeId));
        });

        Register(DaemonOperations.MediaStatus, async (_, ct) =>
        {
            var st = runtime.Router.CurrentState;
            var snap = await runtime.GetCurrentWindowsMediaSnapshotAsync(ct).ConfigureAwait(false);
            string? safeArt = snap?.ArtworkBase64 is { Length: > 0 and <= 30000 } a ? a : null;
            object? sessionObj = snap is null ? null : global::BackThread.Transport.WireJson.Object(
                ("source", snap.Source),
                ("title", snap.Title),
                ("artist", snap.Artist),
                ("album", snap.Album),
                ("state", snap.State),
                ("positionSeconds", snap.PositionSeconds),
                ("durationSeconds", snap.DurationSeconds),
                ("canSeek", snap.CanSeek),
                ("canPlay", snap.CanPlay),
                ("canPause", snap.CanPause),
                ("canNext", snap.CanNext),
                ("canPrevious", snap.CanPrevious),
                ("artworkBase64", safeArt));
            return global::BackThread.Transport.WireJson.Object(
                ("owner", st.Owner.ToString()),
                ("mode", st.Mode.ToString()),
                ("stage", st.Stage.ToString()),
                ("provider", st.Provider),
                ("title", st.Title),
                ("artist", st.Artist),
                ("positionSeconds", st.PositionSeconds),
                ("durationSeconds", st.DurationSeconds),
                ("isPlaying", st.IsPlaying),
                ("generation", st.Generation),
                ("session", sessionObj));
        });
        Register(DaemonOperations.MediaSubmit, async (p, ct) =>
        {
            bool offloadCurrent = p.TryGetProperty("offloadCurrent", out var oc) && oc.ValueKind == JsonValueKind.True;
            if (offloadCurrent)
                return await runtime.OffloadCurrentWindowsMediaAsync(null, null, ct).ConfigureAwait(false);

            string url = RequireString(p, "url", 4096);
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                throw new InvalidDataException("Only absolute http(s) URLs can be handed off");
            return await runtime.SubmitMediaAsync(new MediaSubmissionRequest(Url: uri.ToString(), Mode: PlaybackMode.Auto, AutoPauseWindowsOnConfirm: true), ct).ConfigureAwait(false);
        });
        Register(DaemonOperations.MediaCommand, async (p, ct) =>
        {
            string command = RequireString(p, "command", 16).ToLowerInvariant();
            if (!DaemonOperations.AllowedMediaCommands.Contains(command))
                throw new InvalidDataException("Unsupported media command");
            double seconds = p.TryGetProperty("seconds", out var s) && s.ValueKind == JsonValueKind.Number ? Math.Clamp(s.GetDouble(), 0, 86_400) : 0;
            string? target = OptionalString(p, "target", 16);
            if (target is not (null or "windows" or "iphone"))
                throw new InvalidDataException("target must be windows or iphone");
            return await runtime.MediaCommandAsync(command, seconds, null, null, target, ct).ConfigureAwait(false);
        });
        Register(DaemonOperations.MediaReturn, async (p, ct) =>
            await runtime.ReturnToWindowsAsync(OptionalBool(p, "resumeWindows") ?? true, ct).ConfigureAwait(false));

        Register(DaemonOperations.OffloadStatus, (_, _) => Done(runtime.GetOffloadSnapshot()));
        Register(DaemonOperations.OffloadEvaluate, (p, _) =>
        {
            string kind = RequireString(p, "kind", 32);
            long bytes = p.TryGetProperty("payloadBytes", out var b) && b.TryGetInt64(out long lb) ? Math.Clamp(lb, 0, 1L << 34) : 0;
            double pcMs = p.TryGetProperty("estimatedPcComputeMs", out var e) && e.ValueKind == JsonValueKind.Number ? Math.Clamp(e.GetDouble(), 0, 3_600_000) : 0;
            return Done(runtime.EvaluateOffload(new OffloadCandidate(kind, bytes, pcMs)));
        });
        Register(DaemonOperations.PowerProfileSet, (p, _) =>
            Done(global::BackThread.Transport.WireJson.Object(("powerProfile", runtime.SetPowerProfile(RequireEnum<PowerProfile>(p, "profile"))))));

        Register(DaemonOperations.GpuSample, (_, _) => Done(global::BackThread.Transport.WireJson.Object(("gpus", runtime.SampleGpu()))));
        Register(DaemonOperations.ProcessesSample, (p, _) =>
        {
            int limit = p.TryGetProperty("limit", out var l) && l.TryGetInt32(out int li) ? Math.Clamp(li, 1, 25) : 10;
            return Done(global::BackThread.Transport.WireJson.Object(("processes", runtime.SampleProcesses(limit))));
        });
        Register(DaemonOperations.DevSample, async (_, ct) => await runtime.SampleDevSessionsAsync(ct).ConfigureAwait(false));

        Register(DaemonOperations.RulesStatus, (_, _) => Done(runtime.GetRulesStatus()));
        Register(DaemonOperations.RulesPause, (p, _) =>
        {
            int minutes = p.TryGetProperty("minutes", out var m) && m.TryGetInt32(out int mi) ? Math.Clamp(mi, 0, 24 * 60) : 60;
            runtime.PauseRules(minutes);
            return Done(runtime.GetRulesStatus());
        });
        Register(DaemonOperations.ChargeGuardStatus, (_, _) => Done(runtime.GetChargeGuardStatus()));
        Register(DaemonOperations.NotificationsStatus, (_, _) => Done(NotificationStatus()));
        Register(DaemonOperations.OmniPushStatus, (_, _) => Done(runtime.OmniPush.GetStatus()));
        Register(DaemonOperations.OmniPushSave, (p, _) =>
        {
            var update = WireJson.Read<OmniPushSettingsUpdateRequest>(p, Json)
                ?? throw new InvalidDataException("Invalid OmniPush settings payload");
            return Done(runtime.OmniPush.UpdateSettings(update));
        });
        Register(DaemonOperations.OmniPushTest, async (_, ct) =>
            await runtime.SendTestNotificationAsync(ct).ConfigureAwait(false));
        Register(DaemonOperations.CompatibilityProbe, (_, _) => Done(WireJson.Object(("protocolVersion", "2.0"), ("sdkVersion", "1.1.4"))));
        Register(DaemonOperations.MeshStatus, (_, _) => Done(runtime.Mesh.GetStatusSnapshot()));
        Register(DaemonOperations.MeshRoleSet, (p, _) =>
        {
            string role = RequireString(p, "role", 16);
            if (!role.Equals("Master", StringComparison.OrdinalIgnoreCase) && !role.Equals("Peer", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("role must be Master or Peer");
            string? masterPcId = OptionalString(p, "masterPcId", 64);
            return Done(runtime.Mesh.SetRole(new MeshRoleSetRequest(role, masterPcId)));
        });
        Register(DaemonOperations.MeshPairMaster, async (p, ct) =>
        {
            string uri = RequireString(p, "pairingUri", 1024);
            return await runtime.Mesh.PairWithMasterAsync(uri, ct).ConfigureAwait(false);
        });
        Register(DaemonOperations.MeshLayoutSet, async (p, ct) =>
        {
            var req = WireJson.Read<MeshLayoutUpdateRequest>(p, Json)
                ?? throw new InvalidDataException("Invalid mesh layout update payload");
            if (req.Nodes is null || req.Nodes.Length > 16)
                throw new InvalidDataException("At most 16 mesh nodes are supported");
            return await runtime.Mesh.UpdateLayoutAsync(req, ct).ConfigureAwait(false);
        });
        Register(DaemonOperations.MeshKvmSettingsSet, (p, _) =>
        {
            var req = WireJson.Read<MeshKvmSettingsRequest>(p, Json)
                ?? throw new InvalidDataException("Invalid KVM settings payload");
            return Done(runtime.Mesh.UpdateKvmSettings(req));
        });
        Register(DaemonOperations.MeshKvmRelease, (_, _) =>
        {
            runtime.Mesh.ReleaseKvmControl();
            return Done(runtime.Mesh.GetStatusSnapshot());
        });
        Register(DaemonOperations.MeshTransferCancel, (p, _) =>
        {
            string transferId = RequireString(p, "transferId", 64);
            runtime.Mesh.CancelTransfer(transferId);
            return Done(runtime.Mesh.GetStatusSnapshot());
        });
        Register(DaemonOperations.MeshClipboardStatus, (_, _) =>
            Done(runtime.Mesh.Clipboard.GetStatusSnapshot(includeFullText: false)));
        Register(DaemonOperations.MeshClipboardSet, (p, _) =>
        {
            var req = WireJson.Read<ClipboardSetRequest>(p, Json)
                ?? throw new InvalidDataException("Invalid clipboard settings payload");
            return Done(runtime.Mesh.Clipboard.UpdateSettings(req));
        });
        Register(DaemonOperations.MeshClipboardPush, async (p, ct) =>
        {
            var req = WireJson.Read<ClipboardPushRequest>(p, Json)
                ?? throw new InvalidDataException("Invalid clipboard push payload");
            bool ok = await runtime.Mesh.Clipboard.PushManualAsync(req, ct).ConfigureAwait(false);
            return WireJson.Object(("pushed", ok), ("status", runtime.Mesh.Clipboard.GetStatusSnapshot(includeFullText: false)));
        });
        Register(DaemonOperations.CompanionStatus, (_, _) =>
            Done(runtime.Companion.GetStatusSnapshot()));
        Register(DaemonOperations.CompanionAssign, (p, _) =>
        {
            var req = WireJson.Read<CompanionAssignRequest>(p, Json)
                ?? throw new InvalidDataException("Invalid companion assign payload");
            return Done(runtime.Companion.AssignDevice(req));
        });
        Register(DaemonOperations.CompanionWindowsList, (_, _) =>
            Done(runtime.Companion.ListWindows()));
        Register(DaemonOperations.CompanionCameraRequest, async (p, ct) =>
        {
            string deviceId = RequireString(p, "deviceId", 64);
            await runtime.Companion.RequestCameraCaptureAsync(deviceId, ct).ConfigureAwait(false);
            return WireJson.Object(("requested", true), ("deviceId", deviceId));
        });
        Register(DaemonOperations.CompanionSurfacePush, async (p, ct) =>
        {
            var doc = WireJson.Read<CompanionSurfaceDocument>(p, Json)
                ?? throw new InvalidDataException("Invalid companion surface document");
            await runtime.Companion.HandlePluginSurfacePushAsync(doc, ct).ConfigureAwait(false);
            return WireJson.Object(("accepted", true), ("profileId", doc.ProfileId));
        });
        Register(DaemonOperations.CompanionTestPush, async (p, ct) =>
        {
            var req = WireJson.Read<CompanionTestRequest>(p, Json)
                ?? throw new InvalidDataException("Invalid companion test payload");
            return await runtime.Companion.PushTestSurfaceAsync(req.DeviceId, req.Preset, req.PortalWindowId, ct).ConfigureAwait(false);
        });
        Register(DaemonOperations.CompanionPrioritySet, async (p, ct) =>
        {
            var req = WireJson.Read<CompanionPrioritySetRequest>(p, Json)
                ?? throw new InvalidDataException("Invalid companion priority payload");
            return await runtime.Companion.SetPriorityOrderAsync(req.ProfileOrder, ct).ConfigureAwait(false);
        });
        Register(DaemonOperations.CompanionPinSet, async (p, ct) =>
        {
            var req = WireJson.Read<CompanionPinSetRequest>(p, Json)
                ?? throw new InvalidDataException("Invalid companion pin payload");
            return await runtime.Companion.SetPinAsync(req, ct).ConfigureAwait(false);
        });
        Register(DaemonOperations.CronStatus, (_, _) =>
            Done(runtime.Cron.GetStatusSnapshot()));
        Register(DaemonOperations.CronJobUpsert, (p, _) =>
        {
            var req = WireJson.Read<CronUpsertRequest>(p, Json)
                ?? throw new InvalidDataException("Invalid cron job payload");
            return Done(runtime.Cron.UpsertJob(req));
        });
        Register(DaemonOperations.CronJobDelete, (p, _) =>
        {
            var req = WireJson.Read<CronDeleteRequest>(p, Json)
                ?? throw new InvalidDataException("Invalid cron delete payload");
            return Done(WireJson.Object(("deleted", runtime.Cron.DeleteJob(req.Id)), ("id", req.Id)));
        });
        Register(DaemonOperations.CronSync, async (_, ct) =>
            await runtime.Cron.SyncToPeerAsync(ct).ConfigureAwait(false));
        Register(DaemonOperations.CronRunNow, async (p, ct) =>
        {
            var req = WireJson.Read<CronRunNowRequest>(p, Json)
                ?? throw new InvalidDataException("Invalid cron run request");
            return await runtime.Cron.RunJobNowAsync(req, ct).ConfigureAwait(false);
        });
        Register(DaemonOperations.CronLogsFetch, async (p, ct) =>
        {
            int limit = p.TryGetProperty("limit", out var lEl) && lEl.TryGetInt32(out int l) ? Math.Clamp(l, 1, 25) : 20;
            return await runtime.Cron.FetchLogsFromPeerAsync(limit, ct).ConfigureAwait(false);
        });
        Register(DaemonOperations.CronAlertsDrain, async (_, ct) =>
            await runtime.DrainCronAlertsAndNotifyAsync("iphone", "iPhone", ct).ConfigureAwait(false));
        Register(DaemonOperations.LiveActivityQuery, (_, _) =>
        {
            var now = DateTimeOffset.UtcNow;
            int connected = runtime.ListPeers().Length;
            var mode = runtime.CurrentAudioControlState().Mode;
            LiveActivityItem[] items = connected == 0 ? [] :
                [new(DaemonContract.AppId, "audio", mode.ToString(), connected.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + " connected", DaemonOperations.AudioModeSet, now, now.AddMinutes(1), 0)];
            return Done(JsonSerializer.SerializeToElement(new LiveActivitySnapshot(DaemonContract.AppId, now, items),
                ThinModuleJsonContext.Default.LiveActivitySnapshot));
        });

        Register(DaemonOperations.DiagnosticsSnapshot, (_, _) => Done(CaptureDiagnostics()));
        Register(DaemonOperations.LogsTail, (p, _) =>
        {
            int count = p.TryGetProperty("count", out var c) && c.TryGetInt32(out int ci) ? Math.Clamp(ci, 1, 200) : 50;
            return Done(global::BackThread.Transport.WireJson.Object(("lines", log.Tail(count))));
        });
        Register(DaemonOperations.DaemonShutdown, (_, _) =>
        {
            log.Write("Shutdown requested by dashboard");
            // Reply first, then stop the daemon so the dashboard receives a signed OK.
            _ = Task.Run(async () =>
            {
                await Task.Delay(150).ConfigureAwait(false);
                onShutdownRequested();
            });
            return Done(global::BackThread.Transport.WireJson.Object(("stopping", true)));
        });
    }

    private object NotificationStatus()
    {
        var previews = isolatedPreviews?.Read() ?? runtime.RecentNotificationPreviews();
        var diagnostics = isolatedPreviews is null
            ? runtime.NotificationDiagnostics()
            : new NotificationCollectorDiagnostics("Disabled", false, false, 0, 0, null, "Isolated IPC fixture.");
        var json = NotificationPreviewJsonContext.Default.NotificationPreviewArray;
        // Keep room for diagnostics and the signed envelope, even if each string needs escaping.
        const int previewBudget = 36 * 1024;
        byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(previews, json);
        while (encoded.Length > previewBudget && previews.Length > 1)
        {
            int count = Math.Max(1, (int)((long)previews.Length * previewBudget / encoded.Length));
            previews = previews[..count];
            encoded = JsonSerializer.SerializeToUtf8Bytes(previews, json);
        }
        using var payload = JsonDocument.Parse(encoded);
        return WireJson.Object(
            ("status", diagnostics.AccessStatus),
            ("diagnostics", diagnostics),
            ("notifications", payload.RootElement.Clone()));
    }

    private object StartPairing()
    {
        var session = runtime.StartQrPairing();
        byte[] png = QrPairingService.RenderPng(session.PairingUri, pixelsPerModule: 5);
        // SvgMarkup is intentionally omitted: the PNG is ~10x smaller and keeps the signed envelope far below 64 KiB.
        return global::BackThread.Transport.WireJson.Object(
            ("attempt", session.Attempt),
            ("pairingUri", session.PairingUri),
            ("humanCheckCode", session.HumanCheckCode),
            ("fingerprint", session.Fingerprint),
            ("pcId", session.PcId),
            ("pcName", session.PcName),
            ("port", session.Port),
            ("hosts", session.Hosts),
            ("expiresAtUnixMs", session.ExpiresAtUnixMs),
            ("qrPngBase64", Convert.ToBase64String(png)),
            ("omniPushEnabled", runtime.OmniPush.IsEnabled));
    }

    private object CaptureDiagnostics()
    {
        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        return global::BackThread.Transport.WireJson.Object(
            ("processId", Environment.ProcessId),
            ("version", DaemonContract.Version),
            ("startedUtc", startedUtc),
            ("uptimeSeconds", Math.Round((DateTimeOffset.UtcNow - startedUtc).TotalSeconds, 1)),
            ("workingSetBytes", proc.WorkingSet64),
            ("privateMemoryBytes", proc.PrivateMemorySize64),
            ("gcTotalMemoryBytes", GC.GetTotalMemory(false)),
            ("totalProcessorSeconds", Math.Round(proc.TotalProcessorTime.TotalSeconds, 3)),
            ("threadCount", proc.Threads.Count),
            ("pipeName", server.PipeName),
            ("allowedOperations", operations.Count),
            ("os", Environment.OSVersion.VersionString),
            ("runtime", Environment.Version.ToString()));
    }

    private void Register(string operation, Func<JsonElement, CancellationToken, Task<object?>> handler)
    {
        if (!DaemonOperations.All.Contains(operation) && !(senseFixture && operation == InterAppOperations.SenseSignalPublish))
            throw new InvalidOperationException("Operation is not part of the shared allowlist: " + operation);

        if (isolatedPreviews is not null && operation is not (DaemonOperations.StatusGet or DaemonOperations.PeersList
            or DaemonOperations.NotificationsStatus or DaemonOperations.DaemonShutdown
            or DaemonOperations.LiveActivityQuery or DaemonOperations.CompatibilityProbe or DaemonOperations.AudioModeSet
            or InterAppOperations.SenseSnapshotQuery or InterAppOperations.SenseCapabilitiesQuery or InterAppOperations.SenseSignalPublish
            or InterAppOperations.GestureSnapshotQuery))
            return;

        operations.Add(operation, handler);
    }

    private sealed class ControlExecutor(DaemonIpcHost owner) : ITaskExecutor
    {
        private const string ExecutorId = "backthread.daemon";

        public CapabilityDescriptor DescribeCapabilities() =>
            new(ExecutorId, ExecutorKinds.Local, "BackThread control", owner.operations.Keys.ToHashSet(StringComparer.Ordinal), true);

        public async Task<TaskStatusUpdate> ExecuteAsync(TaskRequest request, Action<TaskStatusUpdate>? onProgress, CancellationToken ct)
        {
            try
            {
                if (!owner.operations.TryGetValue(request.TaskType, out var handler))
                    return Result(TaskExecutionState.Failed, "FORBIDDEN", "Operation is outside the allowlist.");

                string body = request.Payload.GetValueOrDefault("json") ?? "{}";
                using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 8 });
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return Result(TaskExecutionState.Failed, "INVALID_PAYLOAD", "Payload must be a JSON object.");

                object? result = await handler(doc.RootElement, ct).ConfigureAwait(false);
                string json = WireJson.String(result, Json);
                if (Encoding.UTF8.GetByteCount(json) > MaxResponseJsonBytes)
                    return Result(TaskExecutionState.Failed, "RESPONSE_TOO_LARGE", "Response exceeds the IPC budget.");
                return Result(TaskExecutionState.Completed, null, null, json);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (SensePrivacyException) { return Result(TaskExecutionState.Failed, SensePrivacyGuard.ErrorCode, "Signal rejected."); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or JsonException or FormatException)
            {
                return Result(TaskExecutionState.Failed, "INVALID_REQUEST", ex.Message);
            }
            catch (Exception ex)
            {
                owner.log.Write($"IPC {request.TaskType} failed: {ex.GetType().Name}");
                return Result(TaskExecutionState.Failed, "OPERATION_FAILED", "The requested operation failed.");
            }

            TaskStatusUpdate Result(TaskExecutionState state, string? code, string? message, string? json = null) =>
                new(request.TaskId, request.TaskType, request.Generation, ExecutorId, state, message,
                    Output: json is null ? null : new Dictionary<string, string>(StringComparer.Ordinal) { ["json"] = json },
                    ErrorCode: code, UpdatedUtc: DateTimeOffset.UtcNow);
        }

        public Task<TaskStatusUpdate> CancelAsync(string taskId, long generation, string? reason, CancellationToken ct) =>
            Task.FromResult(new TaskStatusUpdate(taskId, "", generation, ExecutorId, TaskExecutionState.Cancelled, reason));
    }
    private static T ReadPeerPayload<T>(JsonElement body) where T : class =>
        WireJson.Read<T>(body, Json) ?? throw new InvalidDataException("Invalid peer payload.");

    private static Task<object?> Done(object? value) => Task.FromResult(value);
    private sealed class SensePrivacyException : Exception;

    private static string RequireString(JsonElement p, string name, int maxLength)
    {
        if (!p.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"'{name}' is required");
        string value = el.GetString()!.Trim();
        if (value.Length == 0 || value.Length > maxLength)
            throw new InvalidDataException($"'{name}' must be 1..{maxLength} characters");
        return value;
    }

    private static string? OptionalString(JsonElement p, string name, int maxLength)
    {
        if (!p.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return null;
        if (el.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"'{name}' must be a string");
        string value = el.GetString()!.Trim();
        if (value.Length > maxLength)
            throw new InvalidDataException($"'{name}' is too long");
        return value.Length == 0 ? null : value.ToLowerInvariant();
    }

    private static bool? OptionalBool(JsonElement p, string name) =>
        p.TryGetProperty(name, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False ? el.GetBoolean() : null;

    private static int RequireInt(JsonElement p, string name, int min, int max)
    {
        if (!p.TryGetProperty(name, out var el) || !el.TryGetInt32(out int value) || value < min || value > max)
            throw new InvalidDataException($"'{name}' must be an integer in [{min}, {max}]");
        return value;
    }

    private static float RequireUnitFloat(JsonElement p, string name)
    {
        if (!p.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Number)
            throw new InvalidDataException($"'{name}' must be a number");
        double value = el.GetDouble();
        if (!double.IsFinite(value) || value < 0 || value > 1)
            throw new InvalidDataException($"'{name}' must be between 0 and 1");
        return (float)value;
    }

    private static TEnum RequireEnum<TEnum>(JsonElement p, string name) where TEnum : struct, Enum
    {
        string raw = RequireString(p, name, 32);
        if (int.TryParse(raw, out _) || !Enum.TryParse<TEnum>(raw, ignoreCase: true, out var value) || !Enum.IsDefined(value))
            throw new InvalidDataException($"'{name}' must be one of: {string.Join(", ", Enum.GetNames<TEnum>())}");
        return value;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(NotificationPreview[]))]
internal sealed partial class NotificationPreviewJsonContext : JsonSerializerContext;
