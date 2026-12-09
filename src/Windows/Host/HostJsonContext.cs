using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using BackThread.Transport;

namespace BackThread.Host;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(HostConfig))]
[JsonSerializable(typeof(PeerSnapshot))]
[JsonSerializable(typeof(PeerSnapshot[]))]
[JsonSerializable(typeof(PeerLeaseStatus))]
[JsonSerializable(typeof(PeerAudioMetadata))]
[JsonSerializable(typeof(PeerAudioStart))]
[JsonSerializable(typeof(PeerTarget))]
[JsonSerializable(typeof(PeerGainRequest))]
[JsonSerializable(typeof(PeerMuteRequest))]
[JsonSerializable(typeof(BackThread.Events.CompanionEvent))]
[JsonSerializable(typeof(LanConfig))]
[JsonSerializable(typeof(OmniPushConfig))]
[JsonSerializable(typeof(OmniPushRegisterRequest))]
[JsonSerializable(typeof(OmniPushRevokeRequest))]
[JsonSerializable(typeof(OmniPushStatusSnapshot))]
[JsonSerializable(typeof(OmniPushSettingsUpdateRequest))]
[JsonSerializable(typeof(OmniPushOriginHealth))]
[JsonSerializable(typeof(OmniPushOriginHealth[]))]
[JsonSerializable(typeof(OmniPushHealthSnapshot))]
[JsonSerializable(typeof(OmniPushAlertDispatchResult))]
[JsonSerializable(typeof(OmniPushWireEnvelope))]
[JsonSerializable(typeof(OmniPushWireHelloAck))]
[JsonSerializable(typeof(OmniPushWireHealth))]
[JsonSerializable(typeof(OmniPushAdminDeviceReply))]
[JsonSerializable(typeof(OmniPushAlertAction))]
[JsonSerializable(typeof(OmniPushAlertAction[]))]
[JsonSerializable(typeof(OmniPushWireAlertPayload))]
[JsonSerializable(typeof(BuiltInRelayDeviceState))]
[JsonSerializable(typeof(BuiltInRelayDeviceState[]))]
[JsonSerializable(typeof(BuiltInRelayPersistedState))]
[JsonSerializable(typeof(SystemTelemetrySnapshot))]
[JsonSerializable(typeof(ClientViewportState))]
[JsonSerializable(typeof(NotificationCollectorDiagnostics))]
[JsonSerializable(typeof(ProcessSummary))]
[JsonSerializable(typeof(GpuAdapterSnapshot))]
[JsonSerializable(typeof(DevSessionSnapshot))]
[JsonSerializable(typeof(ChargeGuardStatus))]
[JsonSerializable(typeof(PhoneBatteryTelemetry))]
[JsonSerializable(typeof(AutomationRuleConfig))]
[JsonSerializable(typeof(RuleActionCommand))]
[JsonSerializable(typeof(LopitanTaskAdapter.LopitanTaskRequestDto))]
[JsonSerializable(typeof(LopitanTaskAdapter.LopitanTaskStatusDto))]
[JsonSerializable(typeof(LopitanTaskAdapter.LopitanCapabilityDto))]
[JsonSerializable(typeof(StreamDeck.StreamDeckConfig))]
[JsonSerializable(typeof(StreamDeck.StreamDeckActionDescriptor))]
[JsonSerializable(typeof(StreamDeck.StreamDeckExecutionResult))]
[JsonSerializable(typeof(StreamDeck.RemoteDeckSnapshot))]
[JsonSerializable(typeof(Mesh.ScreenMetricsSnapshot))]
[JsonSerializable(typeof(Mesh.MeshNodeLayout))]
[JsonSerializable(typeof(Mesh.MeshNodeLayout[]))]
[JsonSerializable(typeof(Mesh.MeshMasterProfile))]
[JsonSerializable(typeof(Mesh.MeshMasterProfile[]))]
[JsonSerializable(typeof(Mesh.MeshKvmConfig))]
[JsonSerializable(typeof(Mesh.MeshNodePositionUpdate))]
[JsonSerializable(typeof(Mesh.MeshNodePositionUpdate[]))]
[JsonSerializable(typeof(Mesh.MeshLayoutUpdateRequest))]
[JsonSerializable(typeof(Mesh.MeshRoleSetRequest))]
[JsonSerializable(typeof(Mesh.MeshPairMasterRequest))]
[JsonSerializable(typeof(Mesh.MeshKvmSettingsRequest))]
[JsonSerializable(typeof(Mesh.MeshActiveTransferSnapshot))]
[JsonSerializable(typeof(Mesh.MeshActiveTransferSnapshot[]))]
[JsonSerializable(typeof(Mesh.MeshStatusSnapshot))]
[JsonSerializable(typeof(Mesh.MeshMasterSummary))]
[JsonSerializable(typeof(Mesh.MeshMasterSummary[]))]
internal partial class HostJsonContext : JsonSerializerContext
{
    #pragma warning disable CA2255 // Register generated contracts before the assembly's first IPC operation.
    [ModuleInitializer]
    internal static void Register()
    {
        WireJson.Register(Default);

    }
    #pragma warning restore CA2255
}
