using System.Runtime.InteropServices;
using System.Text;

namespace BackThread.Ssh;

public interface ISshCredentialStore
{
    bool SavePassword(string deviceId, string username, string password);
    string? TryReadPassword(string deviceId, string username);
    bool DeletePassword(string deviceId, string username);
}

/// <summary>
/// Stores optional user-approved SSH passwords in Windows Credential Manager (advapi32 CredWriteW/CredReadW).
/// Never stores passwords unless explicitly requested by the user, and never pre-populates default passwords.
/// </summary>
public sealed partial class WindowsCredentialManagerSshStore : ISshCredentialStore
{
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;

    private static string TargetName(string deviceId, string username) =>
        $"BackThread:SSH:{deviceId.Trim()}:{username.Trim()}";

    public unsafe bool SavePassword(string deviceId, string username, string password)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            return false;

        byte[] secretBytes = Encoding.Unicode.GetBytes(password);
        nint blobPtr = Marshal.AllocHGlobal(secretBytes.Length);
        try
        {
            Marshal.Copy(secretBytes, 0, blobPtr, secretBytes.Length);
            fixed (char* target = TargetName(deviceId, username), user = username.Trim(), comment = "BackThread Rooted SSH credential")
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

    public string? TryReadPassword(string deviceId, string username)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(username))
            return null;

        if (!CredReadW(TargetName(deviceId, username), CredTypeGeneric, 0, out nint credPtr) || credPtr == nint.Zero)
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

    public bool DeletePassword(string deviceId, string username)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(username))
            return false;
        return CredDeleteW(TargetName(deviceId, username), CredTypeGeneric, 0);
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

public sealed class InMemorySshCredentialStore : ISshCredentialStore
{
    private readonly Dictionary<string, string> _store = new(StringComparer.Ordinal);
    private static string Key(string deviceId, string username) => $"{deviceId.Trim()}:{username.Trim()}";

    public bool SavePassword(string deviceId, string username, string password)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            return false;
        _store[Key(deviceId, username)] = password;
        return true;
    }

    public string? TryReadPassword(string deviceId, string username) =>
        _store.TryGetValue(Key(deviceId, username), out var pw) ? pw : null;

    public bool DeletePassword(string deviceId, string username) =>
        _store.Remove(Key(deviceId, username));
}
