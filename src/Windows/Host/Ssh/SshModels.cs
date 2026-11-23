using System.Text.RegularExpressions;

namespace BackThread.Ssh;

public enum SshAuthMethod
{
    PublicKey = 0,
    KeyboardInteractiveOrAgent = 1
}

public enum SshSessionState
{
    Disconnected = 0,
    Connecting = 1,
    Connected = 2,
    AuthenticationFailed = 3,
    HostKeyMismatch = 4,
    PermissionUnavailable = 5,
    DeviceRevoked = 6
}

public enum RootedFeatureStatus
{
    Supported = 0,
    Unsupported = 1,
    RequiresSsh = 2,
    Connected = 3,
    AuthenticationFailed = 4,
    PermissionUnavailable = 5
}

public enum JailbreakEnvironmentKind
{
    Unknown = 0,
    Rootful = 1,
    Rootless = 2,
    NonRootSsh = 3
}

/// <summary>
/// Configuration for an authenticated SSH connection to a jailbroken iPhone.
/// Username defaults to "root" (configurable). Never embeds default passwords and
/// requires verified server host-key identity (StrictHostKeyChecking=yes).
/// </summary>
public sealed record SshConnectionConfig
{
    public const string DefaultUsername = "root";
    public const int DefaultPort = 22;

    public required string DeviceId { get; init; }
    public required string Host { get; init; }
    public int Port { get; init; } = DefaultPort;
    public string Username { get; init; } = DefaultUsername;
    public SshAuthMethod AuthMethod { get; init; } = SshAuthMethod.PublicKey;
    /// <summary>Path to a user-provisioned SSH private key (never logged or serialized with key material).</summary>
    public string? PrivateKeyPath { get; init; }
    /// <summary>Required known_hosts line or pinned SSH host public key for strict server identity verification.</summary>
    public required string PinnedHostKeyLine { get; init; }
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(8);

    private static readonly Regex SafeHostRegex = new(@"^[a-zA-Z0-9.\-:\[\]]{1,128}$", RegexOptions.Compiled);
    private static readonly Regex SafeUserRegex = new(@"^[a-zA-Z0-9._\-]{1,64}$", RegexOptions.Compiled);

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(DeviceId))
            throw new InvalidOperationException("SSH requires an authorized DeviceId.");
        if (string.IsNullOrWhiteSpace(Host) || !SafeHostRegex.IsMatch(Host.Trim()))
            throw new InvalidOperationException("Invalid SSH host address.");
        if (Port is < 1 or > 65535)
            throw new InvalidOperationException("SSH port must be between 1 and 65535.");
        if (string.IsNullOrWhiteSpace(Username) || !SafeUserRegex.IsMatch(Username.Trim()))
            throw new InvalidOperationException("Invalid SSH username.");
        if (string.IsNullOrWhiteSpace(PinnedHostKeyLine) || PinnedHostKeyLine.Contains('\n') || PinnedHostKeyLine.Contains('\r'))
            throw new InvalidOperationException("SSH host identity verification requires a valid single-line pinned host key (host-key checking cannot be disabled).");
        if (AuthMethod == SshAuthMethod.PublicKey && string.IsNullOrWhiteSpace(PrivateKeyPath))
            throw new InvalidOperationException("Public-key SSH authentication requires a user-configured private key path.");
    }

    public string ToSafeDiagnosticSummary() =>
        $"ssh://{Username}@{Host}:{Port} (device={DeviceId}, auth={AuthMethod}, hostKeyPinned={!string.IsNullOrWhiteSpace(PinnedHostKeyLine)})";
}

public sealed record SshCommandResult(
    bool Succeeded,
    int ExitCode,
    string StandardOutput,
    string StandardError,
    SshSessionState FailureState = SshSessionState.Connected,
    string? DiagnosticMessage = null);

public interface ISshTransport
{
    Task<SshCommandResult> ExecuteAllowlistedAsync(
        SshConnectionConfig config,
        string remoteCommand,
        CancellationToken ct = default);
}
