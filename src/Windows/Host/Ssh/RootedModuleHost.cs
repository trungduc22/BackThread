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
    string DiagnosticSummary);

public sealed record RootedSystemDiagnostics(
    bool Succeeded,
    string UptimeSummary,
    string KernelInfo,
    JailbreakEnvironmentKind Environment,
    string? Error = null);

/// <summary>
/// Strictly allowlisted, SSH-only coordinator for Rooted jailbreak modules.
/// Never executes arbitrary shell commands from UI or BTH1, rejects revoked devices,
/// validates all arguments against strict allowlists, and operates completely
/// independently of BackThread's ordinary USB/Wi-Fi BTH1 transport.
/// </summary>
public sealed class RootedModuleHost
{
    private static readonly Regex SafeIdentifierRegex = new(@"^[a-zA-Z0-9._\-]{1,64}$", RegexOptions.Compiled);

    private readonly ISshTransport _transport;
    private readonly DeviceRegistry _devices;
    private SshConnectionConfig? _activeConfig;
    private SshSessionState _state = SshSessionState.Disconnected;
    private RootedCapabilityReport? _lastCapabilities;

    public RootedModuleHost(ISshTransport transport, DeviceRegistry devices)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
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

    /// <summary>
    /// Connects via authenticated SSH and probes actual jailbreak capabilities without assuming
    /// rootful/rootless privileges from package filenames.
    /// </summary>
    public async Task<RootedCapabilityReport> ConnectAndProbeCapabilitiesAsync(
        SshConnectionConfig config,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();

        if (_devices.IsRevoked(config.DeviceId))
        {
            _state = SshSessionState.DeviceRevoked;
            _activeConfig = null;
            return BuildReport(SshSessionState.DeviceRevoked, JailbreakEnvironmentKind.Unknown, null, null,
                "Device is revoked in BackThread DeviceRegistry; SSH access denied.");
        }

        _state = SshSessionState.Connecting;
        // Single fixed, read-only probe command (no untrusted interpolation).
        const string probeCmd = "id -u; uname -m; test -d /var/jb && echo ROOTLESS || echo ROOTFUL; command -v media-control >/dev/null 2>&1 && echo AUDIO_CLI_OK || echo AUDIO_CLI_NONE";
        var res = await _transport.ExecuteAllowlistedAsync(config, probeCmd, ct).ConfigureAwait(false);
        if (!res.Succeeded)
        {
            _state = res.FailureState;
            _activeConfig = null;
            return BuildReport(res.FailureState, JailbreakEnvironmentKind.Unknown, null, null,
                res.DiagnosticMessage ?? "SSH capability probe failed.");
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

        _activeConfig = config;
        _state = SshSessionState.Connected;
        _lastCapabilities = BuildReport(SshSessionState.Connected, env, uid, prefix,
            $"Authenticated via {config.ToSafeDiagnosticSummary()} (uid={uid}, env={env})",
            hasAudioCli: hasAudioCli);
        return _lastCapabilities;
    }

    /// <summary>
    /// BackThread.Rooted.System: read-only system diagnostics over authenticated SSH.
    /// </summary>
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

    /// <summary>
    /// Validates service identifiers strictly before any scoped SSH service status check
    /// to prevent command injection or untrusted argument interpolation.
    /// </summary>
    public static bool IsSafeServiceIdentifier(string? identifier) =>
        !string.IsNullOrWhiteSpace(identifier) && SafeIdentifierRegex.IsMatch(identifier);

    public async Task<SshCommandResult> QueryServiceStatusAsync(string serviceLabel, CancellationToken ct = default)
    {
        if (!IsSafeServiceIdentifier(serviceLabel))
            return new SshCommandResult(false, -1, "", "", SshSessionState.PermissionUnavailable, "Rejected untrusted service identifier.");

        var guard = EnsureAuthorizedSession();
        if (guard is not null)
            return new SshCommandResult(false, -1, "", "", _state, guard);

        // Strictly allowlisted read-only launchctl print/list check using validated identifier only.
        string cmd = $"launchctl list | grep -F -- '{serviceLabel}' || true";
        return await _transport.ExecuteAllowlistedAsync(_activeConfig!, cmd, ct).ConfigureAwait(false);
    }

    private string? EnsureAuthorizedSession()
    {
        if (_activeConfig is null || _state != SshSessionState.Connected)
            return "SSH session is not connected.";
        if (_devices.IsRevoked(_activeConfig.DeviceId))
        {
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
        bool hasAudioCli = false)
    {
        bool connected = state == SshSessionState.Connected;
        bool hasRoot = uid == 0;

        RootedFeatureStatus MapStatus(bool supportedWhenConnected, bool requiresRoot = true)
        {
            if (state == SshSessionState.AuthenticationFailed) return RootedFeatureStatus.AuthenticationFailed;
            if (state == SshSessionState.DeviceRevoked) return RootedFeatureStatus.PermissionUnavailable;
            if (!connected) return RootedFeatureStatus.RequiresSsh;
            if (requiresRoot && !hasRoot) return RootedFeatureStatus.PermissionUnavailable;
            return supportedWhenConnected ? RootedFeatureStatus.Supported : RootedFeatureStatus.Unsupported;
        }

        var features = new List<RootedFeatureDescriptor>
        {
            new("ssh.connection", "SSH Connection", "SSH Connection",
                connected ? RootedFeatureStatus.Connected : (state == SshSessionState.AuthenticationFailed ? RootedFeatureStatus.AuthenticationFailed : RootedFeatureStatus.RequiresSsh),
                connected ? $"Connected (uid={uid}, {env})" : "Configure host, port, username (default: root), and public key"),
            new("rooted.diagnostics", "System Diagnostics", "Diagnostics",
                MapStatus(true, requiresRoot: false),
                connected ? $"Prefix {prefix ?? "/"} ({env})" : "Requires authenticated SSH"),
            new("rooted.services", "Device Services Status", "Device Services",
                MapStatus(true, requiresRoot: true),
                hasRoot ? "Read-only launchctl service inspection over SSH" : "Requires root SSH privileges"),
            new("rooted.audio.system-volume", "Privileged System Volume (SSH)", "Privileged Audio",
                MapStatus(hasAudioCli, requiresRoot: true),
                hasAudioCli
                    ? "Verified SSH audio CLI detected"
                    : "Unsupported on target device (no verified SSH system-volume CLI; ordinary Stock app-gain sync remains active)")
        };

        return new RootedCapabilityReport(state, env, uid, hasRoot, prefix, features, summary);
    }
}
