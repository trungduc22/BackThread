using System.Text.RegularExpressions;
using BackThread.Ssh;
using BackThread.Transport;

namespace BackThread.Rooted;

public sealed record RootedFeatureDescriptor(
    string Id,
    string Title,
    string Category,
    RootedFeatureStatus Status,
    string Detail);

public sealed record RootedCapabilityReport(
    SshSessionState SessionState,
    JailbreakEnvironmentKind Environment,
    int? EffectiveUid,
    bool HasRootPrivileges,
    string? JailbreakPrefix,
    IReadOnlyList<RootedFeatureDescriptor> Features,
    string DiagnosticSummary,
    SshFailureReason FailureReason = SshFailureReason.None);

public sealed record RootedSystemDiagnostics(
    bool Succeeded,
    string UptimeSummary,
    string KernelInfo,
    JailbreakEnvironmentKind Environment,
    string? Error = null);

/// <summary>
/// Strictly allowlisted, SSH-only coordinator for Rooted jailbreak modules.
/// Supports user-provided password, public-key, and SSH-agent authentication with
/// optional Windows Credential Manager storage. Never embeds default passwords,
/// rejects revoked devices, validates all arguments, and remains independent from BTH1.
/// </summary>
public sealed class RootedModuleHost
{
    private static readonly Regex SafeIdentifierRegex = new(@"^[a-zA-Z0-9._\-]{1,64}$", RegexOptions.Compiled);

    private readonly ISshTransport _transport;
    private readonly DeviceRegistry _devices;
    private readonly ISshCredentialStore _credentialStore;
    private SshConnectionConfig? _activeConfig;
    private SshSessionState _state = SshSessionState.Disconnected;
    private RootedCapabilityReport? _lastCapabilities;

    public RootedModuleHost(
        ISshTransport transport,
        DeviceRegistry devices,
        ISshCredentialStore? credentialStore = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        _credentialStore = credentialStore ?? new WindowsCredentialManagerSshStore();
    }

    public SshSessionState State => _state;
    public RootedCapabilityReport? LastCapabilities => _lastCapabilities;
    public string ActiveEndpointSummary => _activeConfig?.ToSafeDiagnosticSummary() ?? "Disconnected";

    public void Disconnect()
    {
        _activeConfig = null;
        _state = SshSessionState.Disconnected;
        _lastCapabilities = null;
    }

    public bool ForgetSavedPassword(string deviceId, string username = SshConnectionConfig.DefaultUsername) =>
        _credentialStore.DeletePassword(deviceId, username);

    /// <summary>
    /// Connects via authenticated SSH (public-key, SSH-agent, or user-provided password)
    /// and probes actual jailbreak capabilities without assuming rootful/rootless privileges.
    /// </summary>
    public async Task<RootedCapabilityReport> ConnectAndProbeCapabilitiesAsync(
        SshConnectionConfig config,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Validate(allowStoredPasswordFallback: true);

        if (_devices.IsRevoked(config.DeviceId))
        {
            _credentialStore.DeletePassword(config.DeviceId, config.Username);
            _state = SshSessionState.DeviceRevoked;
            _activeConfig = null;
            return BuildReport(SshSessionState.DeviceRevoked, JailbreakEnvironmentKind.Unknown, null, null,
                "Device is revoked in BackThread DeviceRegistry; SSH access denied.",
                failureReason: SshFailureReason.DeviceRevoked);
        }

        // Resolve user-entered password or opt-in saved credential (never any hardcoded/default password).
        SshConnectionConfig effectiveConfig = config;
        if (config.AuthMethod == SshAuthMethod.Password && string.IsNullOrEmpty(config.Password))
        {
            string? stored = _credentialStore.TryReadPassword(config.DeviceId, config.Username);
            if (string.IsNullOrEmpty(stored))
            {
                _state = SshSessionState.AuthenticationFailed;
                return BuildReport(SshSessionState.AuthenticationFailed, JailbreakEnvironmentKind.Unknown, null, null,
                    "Password authentication requires a user-entered password or a previously saved credential.",
                    failureReason: SshFailureReason.ConfigurationError);
            }
            effectiveConfig = config with { Password = stored };
        }

        effectiveConfig.Validate(allowStoredPasswordFallback: false);
        _state = SshSessionState.Connecting;

        // Single fixed, read-only probe command (no untrusted interpolation).
        const string probeCmd = "id -u; uname -m; test -d /var/jb && echo ROOTLESS || echo ROOTFUL; command -v media-control >/dev/null 2>&1 && echo AUDIO_CLI_OK || echo AUDIO_CLI_NONE";
        var res = await _transport.ExecuteAllowlistedAsync(effectiveConfig, probeCmd, ct).ConfigureAwait(false);
        if (!res.Succeeded)
        {
            _state = res.FailureState;
            _activeConfig = null;
            return BuildReport(res.FailureState, JailbreakEnvironmentKind.Unknown, null, null,
                res.DiagnosticMessage ?? "SSH capability probe failed.",
                failureReason: res.FailureReason);
        }

        // Persist password ONLY if the user explicitly opted in AND authentication succeeded.
        if (effectiveConfig.AuthMethod == SshAuthMethod.Password &&
            effectiveConfig.RememberPassword &&
            !string.IsNullOrEmpty(effectiveConfig.Password))
        {
            _credentialStore.SavePassword(effectiveConfig.DeviceId, effectiveConfig.Username, effectiveConfig.Password);
        }

        var lines = (res.StandardOutput ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        int? uid = lines.Length > 0 && int.TryParse(lines[0], out int parsedUid) ? parsedUid : null;
        bool hasRoot = uid == 0;
        bool isRootless = lines.Any(l => string.Equals(l, "ROOTLESS", StringComparison.Ordinal));
        bool hasAudioCli = lines.Any(l => string.Equals(l, "AUDIO_CLI_OK", StringComparison.Ordinal));

        var env = !hasRoot
            ? JailbreakEnvironmentKind.NonRootSsh
            : (isRootless ? JailbreakEnvironmentKind.Rootless : JailbreakEnvironmentKind.Rootful);
        string prefix = isRootless ? "/var/jb" : "/";

        _activeConfig = effectiveConfig;
        _state = SshSessionState.Connected;
        var reason = hasRoot ? SshFailureReason.None : SshFailureReason.InsufficientPrivileges;
        string summary = hasRoot
            ? $"Authenticated via {effectiveConfig.ToSafeDiagnosticSummary()} (uid={uid}, env={env})"
            : $"Authenticated via {effectiveConfig.ToSafeDiagnosticSummary()} with non-root privileges (uid={uid}); root-only features unavailable.";

        _lastCapabilities = BuildReport(SshSessionState.Connected, env, uid, prefix, summary, hasAudioCli: hasAudioCli, failureReason: reason);
        return _lastCapabilities;
    }

    public async Task<RootedSystemDiagnostics> GetSystemDiagnosticsAsync(CancellationToken ct = default)
    {
        var guard = EnsureAuthorizedSession();
        if (guard is not null)
            return new RootedSystemDiagnostics(false, "", "", JailbreakEnvironmentKind.Unknown, guard);

        const string diagCmd = "uptime; uname -srm";
        var res = await _transport.ExecuteAllowlistedAsync(_activeConfig!, diagCmd, ct).ConfigureAwait(false);
        if (!res.Succeeded)
        {
            _state = res.FailureState;
            return new RootedSystemDiagnostics(false, "", "", JailbreakEnvironmentKind.Unknown, res.DiagnosticMessage);
        }

        var lines = (res.StandardOutput ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new RootedSystemDiagnostics(
            true,
            lines.Length > 0 ? lines[0] : "",
            lines.Length > 1 ? lines[1] : "",
            _lastCapabilities?.Environment ?? JailbreakEnvironmentKind.Unknown);
    }

    public static bool IsSafeServiceIdentifier(string? identifier) =>
        !string.IsNullOrWhiteSpace(identifier) && SafeIdentifierRegex.IsMatch(identifier);

    public async Task<SshCommandResult> QueryServiceStatusAsync(string serviceLabel, CancellationToken ct = default)
    {
        if (!IsSafeServiceIdentifier(serviceLabel))
            return new SshCommandResult(false, -1, "", "", SshSessionState.PermissionUnavailable,
                "Rejected untrusted service identifier.", SshFailureReason.ConfigurationError);

        var guard = EnsureAuthorizedSession();
        if (guard is not null)
            return new SshCommandResult(false, -1, "", "", _state, guard,
                _state == SshSessionState.DeviceRevoked ? SshFailureReason.DeviceRevoked : SshFailureReason.ConfigurationError);

        string cmd = $"launchctl list | grep -F -- '{serviceLabel}' || true";
        return await _transport.ExecuteAllowlistedAsync(_activeConfig!, cmd, ct).ConfigureAwait(false);
    }

    private string? EnsureAuthorizedSession()
    {
        if (_activeConfig is null || _state != SshSessionState.Connected)
            return "SSH session is not connected.";
        if (_devices.IsRevoked(_activeConfig.DeviceId))
        {
            _credentialStore.DeletePassword(_activeConfig.DeviceId, _activeConfig.Username);
            Disconnect();
            _state = SshSessionState.DeviceRevoked;
            return "Device was revoked; privileged SSH access terminated.";
        }
        return null;
    }

    private static RootedCapabilityReport BuildReport(
        SshSessionState state,
        JailbreakEnvironmentKind env,
        int? uid,
        string? prefix,
        string summary,
        bool hasAudioCli = false,
        SshFailureReason failureReason = SshFailureReason.None)
    {
        bool connected = state == SshSessionState.Connected;
        bool hasRoot = uid == 0;

        RootedFeatureStatus MapStatus(bool supportedWhenConnected, bool requiresRoot = true)
        {
            if (state == SshSessionState.AuthenticationFailed) return RootedFeatureStatus.AuthenticationFailed;
            if (state is SshSessionState.DeviceRevoked or SshSessionState.HostKeyMismatch) return RootedFeatureStatus.PermissionUnavailable;
            if (!connected) return RootedFeatureStatus.RequiresSsh;
            if (requiresRoot && !hasRoot) return RootedFeatureStatus.PermissionUnavailable;
            return supportedWhenConnected ? RootedFeatureStatus.Supported : RootedFeatureStatus.Unsupported;
        }

        var features = new List<RootedFeatureDescriptor>
        {
            new("ssh.connection", "SSH Connection", "SSH Connection",
                connected ? RootedFeatureStatus.Connected : (state == SshSessionState.AuthenticationFailed ? RootedFeatureStatus.AuthenticationFailed : RootedFeatureStatus.RequiresSsh),
                connected ? $"Connected (uid={uid}, {env})" : summary),
            new("rooted.diagnostics", "System Diagnostics", "Diagnostics",
                MapStatus(true, requiresRoot: false),
                connected ? $"Prefix {prefix ?? "/"} ({env})" : "Requires authenticated SSH"),
            new("rooted.services", "Device Services Status", "Device Services",
                MapStatus(true, requiresRoot: true),
                hasRoot ? "Read-only launchctl service inspection over SSH" : "Requires root SSH privileges (uid=0)"),
            new("rooted.audio.system-volume", "Privileged System Volume (SSH)", "Privileged Audio",
                MapStatus(hasAudioCli, requiresRoot: true),
                hasAudioCli
                    ? "Verified SSH audio CLI detected"
                    : "Unsupported on target device (no verified SSH system-volume CLI; ordinary Stock app-gain sync remains active)")
        };

        return new RootedCapabilityReport(state, env, uid, hasRoot, prefix, features, summary, failureReason);
    }
}
