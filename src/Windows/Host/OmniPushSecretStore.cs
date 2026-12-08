using System.Runtime.InteropServices;
using System.Text;

namespace BackThread.Host;

public interface IOmniPushSecretStore
{
    bool SaveSecret(string keyName, string value);
    string? TryReadSecret(string keyName);
    bool DeleteSecret(string keyName);
}

public static class OmniPushSecretKeys
{
    public const string AdminToken = "AdminToken";
    public const string DeskKey = "DeskKey";
    public const string BuiltInSenderSecret = "BuiltInSenderSecret";
}

/// <summary>
/// Stores OmniPush admin token and desk zone key in Windows Credential Manager (DPAPI-backed, per-user).
/// Secrets are never written in plaintext to host or app JSON files.
/// </summary>
public sealed partial class WindowsOmniPushSecretStore : IOmniPushSecretStore
{
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;

    private static string TargetName(string keyName) => $"BackThread:OmniPush:{keyName.Trim()}";

    public unsafe bool SaveSecret(string keyName, string value)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(keyName) || string.IsNullOrEmpty(value))
            return false;

        byte[] secretBytes = Encoding.Unicode.GetBytes(value);
        nint blobPtr = Marshal.AllocHGlobal(secretBytes.Length);
        try
        {
            Marshal.Copy(secretBytes, 0, blobPtr, secretBytes.Length);
            fixed (char* target = TargetName(keyName), user = Environment.UserName, comment = "BackThread OmniPush credential")
            {
                var cred = new NativeCredential
                {
                    Type = CredTypeGeneric,
                    TargetName = (nint)target,
                    UserName = (nint)user,
                    CredentialBlobSize = (uint)secretBytes.Length,
                    CredentialBlob = blobPtr,
                    Persist = CredPersistLocalMachine,
                    Comment = (nint)comment
                };
                return CredWriteW(ref cred, 0);
            }
        }
        finally
        {
            Array.Clear(secretBytes, 0, secretBytes.Length);
            Marshal.Copy(secretBytes, 0, blobPtr, secretBytes.Length);
            Marshal.FreeHGlobal(blobPtr);
        }
    }

    public string? TryReadSecret(string keyName)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(keyName))
            return null;

        if (!CredReadW(TargetName(keyName), CredTypeGeneric, 0, out nint credPtr) || credPtr == nint.Zero)
            return null;

        try
        {
            var cred = Marshal.PtrToStructure<NativeCredential>(credPtr);
            if (cred.CredentialBlob == nint.Zero || cred.CredentialBlobSize == 0)
                return null;

            byte[] bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, (int)cred.CredentialBlobSize);
            try
            {
                return Encoding.Unicode.GetString(bytes);
            }
            finally
            {
                Array.Clear(bytes, 0, bytes.Length);
            }
        }
        finally
        {
            CredFree(credPtr);
        }
    }

    public bool DeleteSecret(string keyName)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(keyName))
            return false;
        return CredDeleteW(TargetName(keyName), CredTypeGeneric, 0);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public nint TargetName;
        public nint Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public nint CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        public nint TargetAlias;
        public nint UserName;
    }

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredWriteW(ref NativeCredential userCredential, uint flags);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredReadW(string target, uint type, uint reservedFlag, out nint credentialPtr);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredDeleteW(string target, uint type, uint flags);

    [LibraryImport("advapi32.dll")]
    private static partial void CredFree(nint buffer);
}

public sealed class InMemoryOmniPushSecretStore : IOmniPushSecretStore
{
    private readonly Dictionary<string, string> _store = new(StringComparer.Ordinal);

    public bool SaveSecret(string keyName, string value)
    {
        if (string.IsNullOrWhiteSpace(keyName) || string.IsNullOrEmpty(value))
            return false;
        _store[keyName.Trim()] = value;
        return true;
    }

    public string? TryReadSecret(string keyName) =>
        _store.TryGetValue(keyName.Trim(), out var v) ? v : null;

    public bool DeleteSecret(string keyName) =>
        _store.Remove(keyName.Trim());
}
