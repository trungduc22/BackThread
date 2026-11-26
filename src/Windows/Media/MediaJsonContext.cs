using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using BackThread.Transport;

namespace BackThread.Media;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(MediaSnapshot))]
[JsonSerializable(typeof(MediaSubmissionRequest))]
[JsonSerializable(typeof(MediaSessionState))]
[JsonSerializable(typeof(HandoffStatusUpdate))]
[JsonSerializable(typeof(AgentMediaSync))]
[JsonSerializable(typeof(HandoffResult))]
[JsonSerializable(typeof(BufferedChunkResult))]
[JsonSerializable(typeof(CapabilityEvaluation))]
[JsonSerializable(typeof(MediaCapabilities))]
[JsonSerializable(typeof(SpotifyTokenSet))]
[JsonSerializable(typeof(SpotifyDevice))]
[JsonSerializable(typeof(SpotifyPlaylist))]
[JsonSerializable(typeof(SpotifyAuthorizationStart))]
[JsonSerializable(typeof(SpotifyPlaybackState))]
[JsonSerializable(typeof(PlaybackMode))]
[JsonSerializable(typeof(PlaybackOwner))]
[JsonSerializable(typeof(HandoffStage))]
[JsonSerializable(typeof(AudioOutputMode))]
[JsonSerializable(typeof(AudioFocusPolicy))]
[JsonSerializable(typeof(AudioControlState))]
internal partial class MediaJsonContext : JsonSerializerContext
{
    #pragma warning disable CA2255 // Register generated contracts before the assembly's first IPC operation.
    [ModuleInitializer]
    internal static void Register()
    {
        WireJson.Register(Default);

    }
    #pragma warning restore CA2255
}
