using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using BackThread.Transport;

namespace BackThread.Worker;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(JobSpec))]
[JsonSerializable(typeof(JobState))]
[JsonSerializable(typeof(JobState[]))]
[JsonSerializable(typeof(TransferSpec))]
[JsonSerializable(typeof(OffloadDecision))]
[JsonSerializable(typeof(OffloadCoordinatorSnapshot))]
[JsonSerializable(typeof(OffloadPolicyConfig))]
[JsonSerializable(typeof(OffloadCandidate))]
[JsonSerializable(typeof(PowerProfile))]
[JsonSerializable(typeof(HostLoadMetrics))]
internal partial class WorkerJsonContext : JsonSerializerContext
{
    #pragma warning disable CA2255 // Register generated contracts before the assembly's first IPC operation.
    [ModuleInitializer]
    internal static void Register()
    {
        WireJson.Register(Default);

    }
    #pragma warning restore CA2255
}
