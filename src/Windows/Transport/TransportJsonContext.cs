using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BackThread.Transport;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(Message))]
[JsonSerializable(typeof(DeviceRegistry.RegistryFileEnvelope))]
[JsonSerializable(typeof(PairedDeviceRecord[]))]
[JsonSerializable(typeof(PairedDeviceRecord))]
[JsonSerializable(typeof(WifiProvisionPayload))]
[JsonSerializable(typeof(OmniPushProvisionBundle))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(PairingSessionSnapshot))]
[JsonSerializable(typeof(ActiveRouteSnapshot))]
[JsonSerializable(typeof(AdaptiveAudioProfile))]
[JsonSerializable(typeof(MeshMasterClaimResult))]
[JsonSerializable(typeof(ParsedPairingUri))]
[JsonSerializable(typeof(MdnsDiscoveredHost))]
[JsonSerializable(typeof(MdnsDiscoveredHost[]))]
[JsonSerializable(typeof(BulkDragItemManifest))]
[JsonSerializable(typeof(BulkDragItemManifest[]))]
[JsonSerializable(typeof(BulkDragOfferManifest))]
[JsonSerializable(typeof(BulkTransferProgress))]
[JsonSerializable(typeof(BulkTransferProgress[]))]
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(ulong))]
[JsonSerializable(typeof(short))]
[JsonSerializable(typeof(ushort))]
[JsonSerializable(typeof(byte))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(TimeSpan))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(byte[]))]
[JsonSerializable(typeof(Uri))]
internal partial class TransportJsonContext : JsonSerializerContext
{

}
