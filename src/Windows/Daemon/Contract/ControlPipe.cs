using System.Security.Cryptography;
using System.Text;
using NativeShellKit.Abstractions.Identity;
using NativeShellKit.Security;
using LopitanCore.Abstractions;
using LopitanCore.Ipc;

namespace BackThread.Desktop;

internal static class ControlPipe
{
    public const string Resource = "backthread.control";
    private static readonly string SessionId = Guid.NewGuid().ToString("N");
    private const string SharedSecret = "ipc_hmac_key";
    public static string GetName(AppIdentity identity, string suffix = "") =>
        EcosystemWireProtocol.GetDefaultPipeName(identity.AppId + ".control.v2" + suffix);

    public static string InstanceSuffix(string? dataDirectory) => dataDirectory is null ? "" :
        "_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.TrimEndingDirectorySeparator(dataDirectory).ToUpperInvariant())))[..16];

    public static LopitanWireAuthenticator CreateAuthenticator(AppIdentity identity)
    {
        using var gate = new Mutex(false, @"Local\BackThreadControlV2Key");
        try
        {
            try
            {
                if (!gate.WaitOne(TimeSpan.FromSeconds(8)))
                    throw new TimeoutException("BackThread control key is busy.");
            }
            catch (AbandonedMutexException)
            {
                // The interrupted creator did not retain the lock.
            }

            var store = new DpapiSecretStore(identity);
            string? encoded = store.TryLoadSecretAsync(SharedSecret).GetAwaiter().GetResult();
            byte[] key = encoded is null ? RandomNumberGenerator.GetBytes(32) : Convert.FromBase64String(encoded);
            try
            {
                if (key.Length != 32)
                    throw new InvalidDataException("The stored control key has the wrong size.");
                if (encoded is null)
                    store.SaveSecretAsync(SharedSecret, Convert.ToBase64String(key)).GetAwaiter().GetResult();
                byte[] v2Key = HMACSHA256.HashData(key, "BackThread:control:v2"u8);
                try { return new(v2Key); }
                finally { CryptographicOperations.ZeroMemory(v2Key); }
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        finally
        {
            try { gate.ReleaseMutex(); } catch (ApplicationException) { }
        }
    }

    public static TaskRequest Request(string operation, string json) =>
        TaskRequest.Create(operation, new Dictionary<string, string>(StringComparer.Ordinal) { ["json"] = json },
            sourceAppId: "backthread.desktop") with
        {
            Scope = new CoordinationScope(Resource, SessionId, operation)
        };
}
