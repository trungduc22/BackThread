using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using BackThread.Desktop;

namespace BackThread.App.Services;

internal readonly record struct EmptyRequest;
internal sealed record DeviceRequest(string DeviceId);
internal sealed record DeckTileRequest(string TileId);
internal sealed record DeckProfileRequest(string ProfileId);
internal sealed record DeckPresetRequest(string PresetId, bool ReplaceActive = false);
internal sealed record AudioModeRequest(string Mode);
internal sealed record AudioVolumeRequest(float Value, string? Layer = null);
internal sealed record AudioMixerRequest(int ProcessId, float? Volume = null, bool? Muted = null);
internal sealed record AudioSyncRequest(bool Enabled);
internal sealed record AudioCalibrationRequest(string DeviceId, string Route, double OffsetMs);
internal sealed record AudioSurroundSetDto(bool? Enabled = null, string? AudioSourceNodeId = null);
internal sealed record AudioSurroundSpeakerDto(
    string NodeId,
    string? Role = null,
    double? StageX = null,
    double? StageY = null,
    double? DelayOffsetMs = null,
    float? Gain = null,
    bool? Muted = null);
internal sealed record AudioSurroundPresetDto(string Preset);
internal sealed record AudioSurroundTestSweepDto(string? NodeId = null);
internal sealed record MediaSubmitRequest(string Url, bool? OffloadCurrent = null);
internal sealed record MediaCommandRequest(string Command, double? Seconds = null, string? Target = null);
internal sealed record MediaReturnRequest(bool ResumeWindows);
internal sealed record OffloadRequest(string Kind, long PayloadBytes, double? EstimatedPcComputeMs = null);
internal sealed record PowerProfileRequest(string Profile);
internal sealed record ProcessesRequest(int? Limit = null);
internal sealed record RulesPauseRequest(int Minutes);
internal sealed record LogsRequest(int Count);
internal sealed record OmniPushSettingsRequest(
    bool Enabled,
    string[] ServerUrls,
    string? AdminToken = null,
    string? DeskKey = null,
    bool GenerateDeskKey = false,
    bool EnableSignals = false,
    int BatteryIntervalSec = 90,
    string? CaDerBase64 = null,
    string? SpkiSha256Base64 = null,
    string? Mode = null);

internal sealed record PeerTargetRequest(string PeerId, long Generation);
internal sealed record PeerGainUpdate(string PeerId, long Generation, float Gain);
internal sealed record PeerMuteUpdate(string PeerId, long Generation, bool Muted);
internal sealed record MeshRoleRequest(string Role, string? MasterPcId = null);
internal sealed record MeshPairMasterRequestDto(string PairingUri);
internal sealed record MeshNodePosDto(string NodeId, int LayoutX, int LayoutY);
internal sealed record MeshLayoutRequestDto(MeshNodePosDto[] Nodes);
internal sealed record MeshKvmSettingsDto(
    bool? KvmEnabled = null,
    bool? FileDragEnabled = null,
    int? EdgeDwellMs = null,
    int? CornerDeadZonePx = null,
    bool? SwapCtrlCmdForMac = null,
    bool? AllowCornerCrossing = null,
    string? RightClickAction = null,
    double? ScrollSensitivity = null,
    bool? QuickJumpHotkeyEnabled = null);
internal sealed record MeshTransferCancelRequestDto(string TransferId);
internal sealed record MeshClipboardSetDto(bool? Enabled = null, bool? SyncImages = null);
internal sealed record MeshClipboardPushDto(string? Text = null, string? HistoryItemId = null);
internal sealed record CompanionAssignDto(string DeviceId, string Mode, string? ProfileId = null, string? PortalWindowId = null);
internal sealed record CompanionTestDto(string DeviceId, string Preset, string? PortalWindowId = null);
internal sealed record CompanionPrioritySetDto(string[] ProfileOrder);
internal sealed record CompanionPinSetDto(string DeviceId, bool Pinned, string? ProfileId = null, string? PortalWindowId = null);
internal sealed record CronJobUpsertDto(
    string? Id,
    string Name,
    bool Enabled,
    string? TemplateId,
    string ShellCommand,
    string? WorkingDirectory,
    string ScheduleKind,
    int IntervalMinutes,
    string TimeOfDay,
    int[]? DaysOfWeek,
    int DayOfMonth,
    string? RunAtUtc,
    string MissedRunPolicy,
    int GraceWindowSeconds,
    int TimeoutSeconds,
    bool NotifyOnFinish,
    bool NotifyOnError,
    bool ApproveCommand);
internal sealed record CronJobDeleteDto(string Id);
internal sealed record CronRunNowDto(string? JobId);
internal sealed record CronLogsFetchDto(int Limit = 20);
internal sealed partial record DashboardPeer(string PeerId, string DeviceId, string PcId, string Route,
    long Generation, float Gain, bool Muted, int PacketMs, bool Selected, bool MixerSupported);
internal sealed partial record DashboardPeerLease(DashboardPeer Peer, string[] Capabilities, int TtlSeconds);

internal sealed record PairingSession(string PairingUri, string HumanCheckCode, string Fingerprint, int Port,
    string[] Hosts, string QrPngBase64, bool OmniPushEnabled = false);
internal sealed record DeckStateResponse(DeckConfigDto Config, JsonElement Catalog);
internal sealed record LogsResponse(string[] Lines);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(EmptyRequest))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(PairingSession))]
[JsonSerializable(typeof(DeviceRequest))]
[JsonSerializable(typeof(DashboardPeer[]))]
[JsonSerializable(typeof(PeerTargetRequest))]
[JsonSerializable(typeof(DashboardPeer))]
[JsonSerializable(typeof(PeerGainUpdate))]
[JsonSerializable(typeof(PeerMuteUpdate))]
[JsonSerializable(typeof(DashboardPeerLease))]
[JsonSerializable(typeof(DeckStateResponse))]
[JsonSerializable(typeof(DeckConfigDto))]
[JsonSerializable(typeof(DeckTileRequest))]
[JsonSerializable(typeof(DeckProfileRequest))]
[JsonSerializable(typeof(DeckPresetRequest))]
[JsonSerializable(typeof(AudioModeRequest))]
[JsonSerializable(typeof(AudioVolumeRequest))]
[JsonSerializable(typeof(AudioMixerRequest))]
[JsonSerializable(typeof(AudioSyncRequest))]
[JsonSerializable(typeof(AudioCalibrationRequest))]
[JsonSerializable(typeof(AudioSurroundSetDto))]
[JsonSerializable(typeof(AudioSurroundSpeakerDto))]
[JsonSerializable(typeof(AudioSurroundPresetDto))]
[JsonSerializable(typeof(AudioSurroundTestSweepDto))]
[JsonSerializable(typeof(MediaSubmitRequest))]
[JsonSerializable(typeof(MediaCommandRequest))]
[JsonSerializable(typeof(MediaReturnRequest))]
[JsonSerializable(typeof(OffloadRequest))]
[JsonSerializable(typeof(PowerProfileRequest))]
[JsonSerializable(typeof(ProcessesRequest))]
[JsonSerializable(typeof(RulesPauseRequest))]
[JsonSerializable(typeof(LogsRequest))]
[JsonSerializable(typeof(OmniPushSettingsRequest))]
[JsonSerializable(typeof(MeshRoleRequest))]
[JsonSerializable(typeof(MeshPairMasterRequestDto))]
[JsonSerializable(typeof(MeshNodePosDto))]
[JsonSerializable(typeof(MeshNodePosDto[]))]
[JsonSerializable(typeof(MeshLayoutRequestDto))]
[JsonSerializable(typeof(MeshKvmSettingsDto))]
[JsonSerializable(typeof(MeshTransferCancelRequestDto))]
[JsonSerializable(typeof(MeshClipboardSetDto))]
[JsonSerializable(typeof(MeshClipboardPushDto))]
[JsonSerializable(typeof(CompanionAssignDto))]
[JsonSerializable(typeof(CompanionTestDto))]
[JsonSerializable(typeof(CompanionPrioritySetDto))]
[JsonSerializable(typeof(CompanionPinSetDto))]
[JsonSerializable(typeof(CronJobUpsertDto))]
[JsonSerializable(typeof(CronJobDeleteDto))]
[JsonSerializable(typeof(CronRunNowDto))]
[JsonSerializable(typeof(CronLogsFetchDto))]
[JsonSerializable(typeof(LogsResponse))]
[JsonSerializable(typeof(UiPrefs))]
[JsonSerializable(typeof(AppSelfTestResult))]
internal sealed partial class AppJsonContext : JsonSerializerContext;

// Keep the payload shape bound to each allowlisted operation, including payload-free reads.
internal static class AppIpcContract
{
    private static readonly AppJsonContext Json = AppJsonContext.Default;
    private static readonly Dictionary<string, Operation> Operations = new(StringComparer.Ordinal)
    {
        [DaemonOperations.StatusGet] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.TelemetryGet] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.LanStatus] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.LanPairStart] = new(Json.EmptyRequest, Json.PairingSession),
        [DaemonOperations.LanDevicesList] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.LanDevicesRevoke] = new(Json.DeviceRequest, Json.JsonElement),
        [DaemonOperations.LanDevicesRemove] = new(Json.DeviceRequest, Json.JsonElement),
        [DaemonOperations.PeersList] = new(Json.EmptyRequest, Json.DashboardPeerArray),
        [DaemonOperations.PeersSelect] = new(Json.PeerTargetRequest, Json.DashboardPeer),
        [DaemonOperations.PeersAudioGainSet] = new(Json.PeerGainUpdate, Json.DashboardPeer),
        [DaemonOperations.PeersAudioMuteSet] = new(Json.PeerMuteUpdate, Json.DashboardPeer),
        [DaemonOperations.PeersLeaseStatus] = new(Json.PeerTargetRequest, Json.DashboardPeerLease),
        [DaemonOperations.DeckState] = new(Json.EmptyRequest, Json.DeckStateResponse),
        [DaemonOperations.DeckSave] = new(Json.DeckConfigDto, Json.DeckStateResponse),
        [DaemonOperations.DeckInvoke] = new(Json.DeckTileRequest, Json.JsonElement),
        [DaemonOperations.DeckProfileSet] = new(Json.DeckProfileRequest, Json.DeckStateResponse),
        [DaemonOperations.DeckPresetApply] = new(Json.DeckPresetRequest, Json.DeckStateResponse),
        [DaemonOperations.AudioState] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.AudioModeSet] = new(Json.AudioModeRequest, Json.JsonElement),
        [DaemonOperations.AudioVolumeSet] = new(Json.AudioVolumeRequest, Json.JsonElement),
        [DaemonOperations.AudioMixerList] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.AudioMixerSet] = new(Json.AudioMixerRequest, Json.JsonElement),
        [DaemonOperations.AudioSyncStatus] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.AudioSyncSet] = new(Json.AudioSyncRequest, Json.JsonElement),
        [DaemonOperations.AudioSyncCalibrate] = new(Json.AudioCalibrationRequest, Json.JsonElement),
        [DaemonOperations.AudioSyncBeep] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.AudioSurroundStatus] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.AudioSurroundSet] = new(Json.AudioSurroundSetDto, Json.JsonElement),
        [DaemonOperations.AudioSurroundSpeakerSet] = new(Json.AudioSurroundSpeakerDto, Json.JsonElement),
        [DaemonOperations.AudioSurroundPresetApply] = new(Json.AudioSurroundPresetDto, Json.JsonElement),
        [DaemonOperations.AudioSurroundTestSweep] = new(Json.AudioSurroundTestSweepDto, Json.JsonElement),
        [DaemonOperations.MediaStatus] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.MediaSubmit] = new(Json.MediaSubmitRequest, Json.JsonElement),
        [DaemonOperations.MediaCommand] = new(Json.MediaCommandRequest, Json.JsonElement),
        [DaemonOperations.MediaReturn] = new(Json.MediaReturnRequest, Json.JsonElement),
        [DaemonOperations.OffloadStatus] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.OffloadEvaluate] = new(Json.OffloadRequest, Json.JsonElement),
        [DaemonOperations.PowerProfileSet] = new(Json.PowerProfileRequest, Json.JsonElement),
        [DaemonOperations.GpuSample] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.ProcessesSample] = new(Json.ProcessesRequest, Json.JsonElement),
        [DaemonOperations.DevSample] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.RulesStatus] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.RulesPause] = new(Json.RulesPauseRequest, Json.JsonElement),
        [DaemonOperations.ChargeGuardStatus] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.NotificationsStatus] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.OmniPushStatus] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.OmniPushSave] = new(Json.OmniPushSettingsRequest, Json.JsonElement),
        [DaemonOperations.OmniPushTest] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.DiagnosticsSnapshot] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.LogsTail] = new(Json.LogsRequest, Json.LogsResponse),
        [DaemonOperations.DaemonShutdown] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.LiveActivityQuery] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.CompatibilityProbe] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.MeshStatus] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.MeshRoleSet] = new(Json.MeshRoleRequest, Json.JsonElement),
        [DaemonOperations.MeshPairMaster] = new(Json.MeshPairMasterRequestDto, Json.JsonElement),
        [DaemonOperations.MeshLayoutSet] = new(Json.MeshLayoutRequestDto, Json.JsonElement),
        [DaemonOperations.MeshKvmSettingsSet] = new(Json.MeshKvmSettingsDto, Json.JsonElement),
        [DaemonOperations.MeshKvmRelease] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.MeshTransferCancel] = new(Json.MeshTransferCancelRequestDto, Json.JsonElement),
        [DaemonOperations.MeshClipboardStatus] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.MeshClipboardSet] = new(Json.MeshClipboardSetDto, Json.JsonElement),
        [DaemonOperations.MeshClipboardPush] = new(Json.MeshClipboardPushDto, Json.JsonElement),
        [DaemonOperations.CompanionStatus] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.CompanionAssign] = new(Json.CompanionAssignDto, Json.JsonElement),
        [DaemonOperations.CompanionWindowsList] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.CompanionCameraRequest] = new(Json.DeviceRequest, Json.JsonElement),
        [DaemonOperations.CompanionSurfacePush] = new(Json.JsonElement, Json.JsonElement),
        [DaemonOperations.CompanionTestPush] = new(Json.CompanionTestDto, Json.JsonElement),
        [DaemonOperations.CompanionPrioritySet] = new(Json.CompanionPrioritySetDto, Json.JsonElement),
        [DaemonOperations.CompanionPinSet] = new(Json.CompanionPinSetDto, Json.JsonElement),
        [DaemonOperations.CronStatus] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.CronJobUpsert] = new(Json.CronJobUpsertDto, Json.JsonElement),
        [DaemonOperations.CronJobDelete] = new(Json.CronJobDeleteDto, Json.JsonElement),
        [DaemonOperations.CronSync] = new(Json.EmptyRequest, Json.JsonElement),
        [DaemonOperations.CronRunNow] = new(Json.CronRunNowDto, Json.JsonElement),
        [DaemonOperations.CronLogsFetch] = new(Json.CronLogsFetchDto, Json.JsonElement),
        [DaemonOperations.CronAlertsDrain] = new(Json.EmptyRequest, Json.JsonElement),
        [LopitanCore.Abstractions.InterAppOperations.GestureSnapshotQuery] = new(Json.EmptyRequest,
            LopitanCore.Abstractions.CognitiveJsonContext.Default.GestureSnapshot),
        [LopitanCore.Abstractions.InterAppOperations.SenseSnapshotQuery] = new(Json.EmptyRequest,
            LopitanCore.Abstractions.WorldSensesJsonContext.Default.SenseSignalArray),
        [LopitanCore.Abstractions.InterAppOperations.SenseCapabilitiesQuery] = new(Json.EmptyRequest,
            LopitanCore.Abstractions.WorldSensesJsonContext.Default.SenseCapabilityDescriptorArray),
    };

    internal static string Encode<T>(string operation, T request) =>
        Get(operation).Request is JsonTypeInfo<T> type
            ? JsonSerializer.Serialize(request, type)
            : throw new ArgumentException($"Invalid request type for {operation}.", nameof(request));

    internal static T Decode<T>(string operation, JsonElement response) =>
        Get(operation).Response is JsonTypeInfo<T> type
            ? response.Deserialize(type) ?? throw new JsonException($"Missing response for {operation}.")
            : throw new ArgumentException($"Invalid response type for {operation}.", nameof(response));

    internal static int Verify(bool requireReflectionDisabled)
    {
        if ((requireReflectionDisabled && JsonSerializer.IsReflectionEnabledByDefault) || DaemonOperations.All.Count != 81 ||
            DaemonOperations.All.Distinct(StringComparer.Ordinal).Count() != Operations.Count ||
            !DaemonOperations.All.All(Operations.ContainsKey))
            throw new InvalidOperationException("App IPC metadata or reflection configuration differs from the daemon allowlist.");

        foreach (var (name, operation) in Operations)
        {
            var sample = Sample(operation.Request);
            string json = JsonSerializer.Serialize(sample, operation.Request);
            object? read = JsonSerializer.Deserialize(json, operation.Request);
            if (read is null || JsonSerializer.Serialize(read, operation.Request) != json)
                throw new InvalidOperationException($"App IPC request did not round trip: {name}");
        }

        using var peers = JsonDocument.Parse("""
            [{"peerId":"peer","deviceId":"iphone","pcId":"pc","route":"Usb","generation":7,"gain":1.25,"muted":true,"packetMs":20,"selected":true,"mixerSupported":true}]
            """);
        var peer = Decode<DashboardPeer[]>(DaemonOperations.PeersList, peers.RootElement).Single();
        var element = peers.RootElement[0];
        if (peer.Generation != 7 || peer.Gain != 1.25f || !peer.Muted || !peer.Selected || peer.PacketMs != 20 ||
            Decode<DashboardPeer>(DaemonOperations.PeersSelect, element) != peer ||
            Decode<DashboardPeer>(DaemonOperations.PeersAudioGainSet, element) != peer ||
            Decode<DashboardPeer>(DaemonOperations.PeersAudioMuteSet, element) != peer)
            throw new InvalidOperationException("App peer snapshot does not match the IPC wire format.");

        using var lease = JsonDocument.Parse("""{"peer":{"peerId":"peer","generation":7},"capabilities":["audio"],"ttlSeconds":30}""");
        var status = Decode<DashboardPeerLease>(DaemonOperations.PeersLeaseStatus, lease.RootElement);
        if (status.Peer.Generation != 7 || status.TtlSeconds != 30 || status.Capabilities.Single() != "audio" ||
            Encode(DaemonOperations.PeersAudioMuteSet, new PeerMuteUpdate("peer", 7, false)) !=
                """{"peerId":"peer","generation":7,"muted":false}""")
            throw new InvalidOperationException("App peer lease or mute payload changed.");

        return Operations.Count;
    }

    private static Operation Get(string operation) => Operations.TryGetValue(operation, out var known)
        ? known : throw new ArgumentException("Operation is not in the shared daemon allowlist.", nameof(operation));

    private static object Sample(JsonTypeInfo type) => type switch
    {
        JsonTypeInfo<EmptyRequest> => new EmptyRequest(),
        JsonTypeInfo<DeviceRequest> => new DeviceRequest("iphone"),
        JsonTypeInfo<PeerTargetRequest> => new PeerTargetRequest("peer", 7),
        JsonTypeInfo<PeerGainUpdate> => new PeerGainUpdate("peer", 7, 1.25f),
        JsonTypeInfo<PeerMuteUpdate> => new PeerMuteUpdate("peer", 7, false),
        JsonTypeInfo<DeckConfigDto> => new DeckConfigDto(),
        JsonTypeInfo<DeckTileRequest> => new DeckTileRequest("tile"),
        JsonTypeInfo<DeckProfileRequest> => new DeckProfileRequest("media"),
        JsonTypeInfo<DeckPresetRequest> => new DeckPresetRequest("media"),
        JsonTypeInfo<AudioModeRequest> => new AudioModeRequest("Both"),
        JsonTypeInfo<AudioVolumeRequest> => new AudioVolumeRequest(.5f),
        JsonTypeInfo<AudioMixerRequest> => new AudioMixerRequest(4, Muted: false),
        JsonTypeInfo<AudioSyncRequest> => new AudioSyncRequest(true),
        JsonTypeInfo<AudioCalibrationRequest> => new AudioCalibrationRequest("iphone", "Wi-Fi", -20),
        JsonTypeInfo<AudioSurroundSetDto> => new AudioSurroundSetDto(Enabled: true, AudioSourceNodeId: "local"),
        JsonTypeInfo<AudioSurroundSpeakerDto> => new AudioSurroundSpeakerDto("iphone", Role: "fl", StageX: -0.7, StageY: -0.7, DelayOffsetMs: 10.0, Gain: 1.0f, Muted: false),
        JsonTypeInfo<AudioSurroundPresetDto> => new AudioSurroundPresetDto("5.1"),
        JsonTypeInfo<AudioSurroundTestSweepDto> => new AudioSurroundTestSweepDto("iphone"),
        JsonTypeInfo<MediaSubmitRequest> => new MediaSubmitRequest("https://example.com/"),
        JsonTypeInfo<MediaCommandRequest> => new MediaCommandRequest("seek", 10, "windows"),
        JsonTypeInfo<MediaReturnRequest> => new MediaReturnRequest(false),
        JsonTypeInfo<OffloadRequest> => new OffloadRequest("ocr.extract", 64),
        JsonTypeInfo<PowerProfileRequest> => new PowerProfileRequest("Balanced"),
        JsonTypeInfo<ProcessesRequest> => new ProcessesRequest(10),
        JsonTypeInfo<RulesPauseRequest> => new RulesPauseRequest(60),
        JsonTypeInfo<LogsRequest> => new LogsRequest(80),
        JsonTypeInfo<OmniPushSettingsRequest> => new OmniPushSettingsRequest(false, ["https://relay.example.org"]),
        JsonTypeInfo<MeshRoleRequest> => new MeshRoleRequest("Master"),
        JsonTypeInfo<MeshPairMasterRequestDto> => new MeshPairMasterRequestDto("backthread://pair#v=1&fp=0000000000000000000000000000000000000000000000000000000000000000&port=23453&h=127.0.0.1&c=abc"),
        JsonTypeInfo<MeshLayoutRequestDto> => new MeshLayoutRequestDto([new MeshNodePosDto("pc", 0, 0)]),
        JsonTypeInfo<MeshKvmSettingsDto> => new MeshKvmSettingsDto(KvmEnabled: true, FileDragEnabled: true, EdgeDwellMs: 120, CornerDeadZonePx: 24, SwapCtrlCmdForMac: true, AllowCornerCrossing: false, RightClickAction: "back_swipe", ScrollSensitivity: 1.0, QuickJumpHotkeyEnabled: true),
        JsonTypeInfo<MeshTransferCancelRequestDto> => new MeshTransferCancelRequestDto("transfer123"),
        JsonTypeInfo<MeshClipboardSetDto> => new MeshClipboardSetDto(Enabled: true, SyncImages: true),
        JsonTypeInfo<MeshClipboardPushDto> => new MeshClipboardPushDto(Text: "hello"),
        JsonTypeInfo<CompanionAssignDto> => new CompanionAssignDto("iphone", "auto", "minecraft"),
        JsonTypeInfo<CompanionTestDto> => new CompanionTestDto("*", "minecraft_demo"),
        JsonTypeInfo<CompanionPrioritySetDto> => new CompanionPrioritySetDto(["meeting", "minecraft", "vscode", "creative", "browser", "chat", "game", "default"]),
        JsonTypeInfo<CompanionPinSetDto> => new CompanionPinSetDto("iphone", true, "minecraft"),
        JsonTypeInfo<CronJobUpsertDto> => new CronJobUpsertDto("job1", "Echo", true, "ios.battery_thermal", "echo hi", null, "interval", 60, "03:00", [1, 3, 5], 1, null, "run_latest_once", 900, 60, false, true, true),
        JsonTypeInfo<CronJobDeleteDto> => new CronJobDeleteDto("job1"),
        JsonTypeInfo<CronRunNowDto> => new CronRunNowDto("job1"),
        JsonTypeInfo<CronLogsFetchDto> => new CronLogsFetchDto(20),
        JsonTypeInfo<JsonElement> => JsonDocument.Parse("""{"profileId":"test","title":"Test","subtitle":"","source":"test","revision":1,"columns":2,"widgets":[]}""").RootElement.Clone(),
        _ => throw new InvalidOperationException("Missing app request fixture.")
    };

    private sealed record Operation(JsonTypeInfo Request, JsonTypeInfo Response);
}
