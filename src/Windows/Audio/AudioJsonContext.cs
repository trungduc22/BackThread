using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using BackThread.Transport;

namespace BackThread.Audio;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PerAppAudioSession))]
[JsonSerializable(typeof(EndpointVolumeSnapshot))]
[JsonSerializable(typeof(LoopbackProbeResult))]
[JsonSerializable(typeof(AudioSyncConfig))]
[JsonSerializable(typeof(AudioSyncSnapshot))]
[JsonSerializable(typeof(SyncDeviceTelemetry))]
[JsonSerializable(typeof(SurroundConfig))]
[JsonSerializable(typeof(SurroundSpeakerSavedConfig))]
[JsonSerializable(typeof(SurroundAudioSourceInfo))]
[JsonSerializable(typeof(SurroundAudioSourceInfo[]))]
[JsonSerializable(typeof(SurroundSpeakerState))]
[JsonSerializable(typeof(SurroundSpeakerState[]))]
[JsonSerializable(typeof(SurroundStatusSnapshot))]
[JsonSerializable(typeof(SurroundSetRequest))]
[JsonSerializable(typeof(SurroundSpeakerUpdateRequest))]
[JsonSerializable(typeof(SurroundPresetRequest))]
[JsonSerializable(typeof(SurroundTestSweepRequest))]
internal partial class AudioJsonContext : JsonSerializerContext
{
    #pragma warning disable CA2255 // Register generated contracts before the assembly's first IPC operation.
    [ModuleInitializer]
    internal static void Register()
    {
        WireJson.Register(Default);
        WireJson.RegisterNamedEnum<SyncGroupStatus>();
        WireJson.RegisterNamedEnum<SyncDeviceStatus>();
    }
    #pragma warning restore CA2255
}
