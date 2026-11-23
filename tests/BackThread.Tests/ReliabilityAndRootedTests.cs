using BackThread.Audio;
using BackThread.Host;
using BackThread.Rooted;
using BackThread.Ssh;
using BackThread.Transport;

namespace BackThread.Tests;

public static class ReliabilityAndRootedTests
{
    public static async Task RunAllAsync(Func<string, Func<Task>, Task> test, CancellationToken ct)
    {
        await test("reconnect.default-config-enables-auto-and-lan", () =>
        {
            var cfg = new HostConfig();
            Check.Equal("auto", cfg.Transport);
            Check.True(cfg.Lan.Enabled, "Lan.Enabled must default to true so paired Wi-Fi devices auto-reconnect after daemon restart");
            return Task.CompletedTask;
        });

        await test("volume.sync-bidirectional-echo-and-reconcile", () =>
        {
            DateTimeOffset now = new(2026, 11, 23, 10, 0, 0, TimeSpan.Zero);
            var sync = new VolumeSyncCoordinator(
                echoWindow: TimeSpan.FromMilliseconds(250),
                minPropagateInterval: TimeSpan.FromMilliseconds(40),
                clock: () => now);

            // Seed startup without triggering a volume jump.
            sync.SeedStartup(0.50f, false);
            Check.Equal(0L, sync.Revision);

            // PC -> Phone update propagates.
            now = now.AddSeconds(1);
            var pcUp = sync.ProcessUpdate(VolumeUpdateOrigin.Windows, 0.72f, false);
            Check.True(pcUp.Accepted && pcUp.ShouldPropagateToPeer);
            Check.Equal(1L, pcUp.Revision);

            // Immediate bounce-back from Phone within 250ms echo window is suppressed (no oscillation).
            now = now.AddMilliseconds(80);
            var echo = sync.ProcessUpdate(VolumeUpdateOrigin.Phone, 0.72f, false);
            Check.True(!echo.Accepted && !echo.ShouldPropagateToPeer);

            // Phone -> PC genuine adjustment after echo window propagates.
            now = now.AddMilliseconds(300);
            var phoneUp = sync.ProcessUpdate(VolumeUpdateOrigin.Phone, 0.40f, false);
            Check.True(phoneUp.Accepted && phoneUp.ShouldPropagateToPeer);
            Check.Equal(2L, phoneUp.Revision);

            // Stale revision from out-of-order packet is rejected.
            var stale = sync.ProcessUpdate(VolumeUpdateOrigin.Phone, 0.90f, false, incomingRevision: 1);
            Check.True(!stale.Accepted);

            // Mute toggles are never throttled even during rapid bursts.
            now = now.AddMilliseconds(10);
            var mute = sync.ProcessUpdate(VolumeUpdateOrigin.Windows, 0.40f, true);
            Check.True(mute.Accepted && mute.ShouldPropagateToPeer && mute.Muted);

            // Reconnect reconciliation generates authoritative snapshot.
            var rec = sync.CreateReconcileSnapshot();
            Check.True(rec.Accepted && rec.ShouldPropagateToPeer && rec.Origin == VolumeUpdateOrigin.Reconcile);
            return Task.CompletedTask;
        });

        await test("ssh.config-enforces-root-default-and-host-key-pinning", () =>
        {
            var valid = new SshConnectionConfig
            {
                DeviceId = "iphone-1",
                Host = "192.168.1.44",
                PrivateKeyPath = "C:/keys/id_ed25519",
                PinnedHostKeyLine = "192.168.1.44 ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAITestKey"
            };
            Check.Equal("root", valid.Username);
            Check.Equal(22, valid.Port);
            valid.Validate();

            // Missing host-key pin MUST fail validation (no insecure host-key bypass allowed).
            var noPin = valid with { PinnedHostKeyLine = "" };
            bool threw = false;
            try { noPin.Validate(); } catch (InvalidOperationException) { threw = true; }
            Check.True(threw, "SSH must reject disabled/empty host-key verification");

            // Missing private key path for PublicKey auth MUST fail validation.
            var noKey = valid with { PrivateKeyPath = null };
            threw = false;
            try { noKey.Validate(); } catch (InvalidOperationException) { threw = true; }
            Check.True(threw, "PublicKey SSH auth must require user-configured private key");

            // Diagnostics summary never leaks private key paths.
            string summary = valid.ToSafeDiagnosticSummary();
            Check.True(!summary.Contains("id_ed25519", StringComparison.OrdinalIgnoreCase));
            return Task.CompletedTask;
        });

        await test("rooted.ssh-capabilities-rootless-injection-and-revocation", async () =>
        {
            var devices = new DeviceRegistry();
            devices.RecordSeen("dev-jb", "iPhone X", "Wi-Fi");

            var cfg = new SshConnectionConfig
            {
                DeviceId = "dev-jb",
                Host = "192.168.1.50",
                PrivateKeyPath = "C:/keys/id_ed25519",
                PinnedHostKeyLine = "192.168.1.50 ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAITestKey"
            };

            // 1. Rootless jailbreak probe (uid=0, /var/jb present, no audio CLI)
            var mockTransport = new FakeSshTransport((c, cmd) =>
                new SshCommandResult(true, 0, "0\narm64\nROOTLESS\nAUDIO_CLI_NONE\n", ""));
            var host = new RootedModuleHost(mockTransport, devices);
            var report = await host.ConnectAndProbeCapabilitiesAsync(cfg, ct);

            Check.Equal(SshSessionState.Connected, report.SessionState);
            Check.Equal(JailbreakEnvironmentKind.Rootless, report.Environment);
            Check.True(report.HasRootPrivileges);
            Check.Equal("/var/jb", report.JailbreakPrefix);
            var audioFeature = report.Features.First(f => f.Id == "rooted.audio.system-volume");
            Check.Equal(RootedFeatureStatus.Unsupported, audioFeature.Status);

            // 2. Reject untrusted command injection in service identifier
            var inj = await host.QueryServiceStatusAsync("com.apple.springboard; rm -rf /", ct);
            Check.True(!inj.Succeeded);
            Check.Equal(SshSessionState.PermissionUnavailable, inj.FailureState);

            // 3. Safe service identifier executes read-only launchctl query
            var safe = await host.QueryServiceStatusAsync("com.openssh.sshd", ct);
            Check.True(safe.Succeeded);

            // 4. Revoking the device immediately blocks privileged SSH access
            devices.Revoke("dev-jb");
            var afterRevoke = await host.GetSystemDiagnosticsAsync(ct);
            Check.True(!afterRevoke.Succeeded);
            Check.Equal(SshSessionState.DeviceRevoked, host.State);

            // 5. Reconnecting a revoked device is refused before touching SSH transport
            int callsBefore = mockTransport.Calls;
            var blocked = await host.ConnectAndProbeCapabilitiesAsync(cfg, ct);
            Check.Equal(SshSessionState.DeviceRevoked, blocked.SessionState);
            Check.Equal(callsBefore, mockTransport.Calls);
        });

        await test("ssh.password-auth-askpass-flags-and-credential-store", async () =>
        {
            var devices = new DeviceRegistry();
            devices.RecordSeen("dev-pw", "iPhone 6", "Wi-Fi");
            var credStore = new InMemorySshCredentialStore();

            var pwCfg = new SshConnectionConfig
            {
                DeviceId = "dev-pw",
                Host = "192.168.1.60",
                Username = "root",
                AuthMethod = SshAuthMethod.Password,
                Password = "user-entered-secret-99",
                RememberPassword = true,
                PinnedHostKeyLine = "192.168.1.60 ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAITestKey"
            };

            // Verify OpenSSH argument builder enables password auth (BatchMode=no, NumberOfPasswordPrompts=1)
            // while keeping StrictHostKeyChecking=yes and NEVER putting the password on the command line.
            var pwArgs = OpenSshTransport.BuildArgumentsForTest(pwCfg, "kh.txt", "id -u");
            Check.True(pwArgs.Contains("BatchMode=no"), "Password auth must disable BatchMode");
            Check.True(pwArgs.Contains("NumberOfPasswordPrompts=1"), "Password auth must allow 1 password prompt");
            Check.True(pwArgs.Contains("StrictHostKeyChecking=yes"), "Password auth must preserve strict host-key verification");
            Check.True(pwArgs.All(a => !a.Contains("user-entered-secret-99", StringComparison.Ordinal)), "Password must never appear in CLI arguments");
            Check.True(!pwCfg.ToSafeDiagnosticSummary().Contains("user-entered-secret-99", StringComparison.Ordinal), "Password must never appear in diagnostic summaries");

            // Verify PublicKey auth keeps BatchMode=yes and NumberOfPasswordPrompts=0.
            var keyCfg = pwCfg with { AuthMethod = SshAuthMethod.PublicKey, PrivateKeyPath = "C:/keys/id_ed25519", Password = null };
            var keyArgs = OpenSshTransport.BuildArgumentsForTest(keyCfg, "kh.txt", "id -u");
            Check.True(keyArgs.Contains("BatchMode=yes"));
            Check.True(keyArgs.Contains("NumberOfPasswordPrompts=0"));
            Check.True(keyArgs.Contains("IdentitiesOnly=yes"));

            // Controlled fixture: Rootful password auth succeeds and persists to credential store ONLY when RememberPassword=true.
            string? seenPassword = null;
            var transport = new FakeSshTransport((c, cmd) =>
            {
                seenPassword = c.Password;
                return new SshCommandResult(true, 0, "0\narm64\nROOTFUL\nAUDIO_CLI_NONE\n", "");
            });
            var host = new RootedModuleHost(transport, devices, credStore);
            var ok = await host.ConnectAndProbeCapabilitiesAsync(pwCfg, ct);
            Check.Equal(SshSessionState.Connected, ok.SessionState);
            Check.Equal(JailbreakEnvironmentKind.Rootful, ok.Environment);
            Check.Equal("/", ok.JailbreakPrefix);
            Check.Equal("user-entered-secret-99", seenPassword);
            Check.Equal("user-entered-secret-99", credStore.TryReadPassword("dev-pw", "root"));

            // Reconnect using saved credential when inline Password is omitted.
            seenPassword = null;
            var reconnectCfg = pwCfg with { Password = null };
            var ok2 = await host.ConnectAndProbeCapabilitiesAsync(reconnectCfg, ct);
            Check.Equal(SshSessionState.Connected, ok2.SessionState);
            Check.Equal("user-entered-secret-99", seenPassword);

            // Forgetting saved password requires explicit re-entry (never falls back to any default password).
            Check.True(host.ForgetSavedPassword("dev-pw", "root"));
            var missingPw = await host.ConnectAndProbeCapabilitiesAsync(reconnectCfg, ct);
            Check.Equal(SshSessionState.AuthenticationFailed, missingPw.SessionState);
            Check.Equal(SshFailureReason.ConfigurationError, missingPw.FailureReason);
        });

        await test("ssh.failure-classification-and-nonroot-privileges", async () =>
        {
            var (s1, r1, _) = OpenSshTransport.ClassifyFailure("ssh: connect to host 192.168.1.99 port 22: Connection refused", SshAuthMethod.Password);
            Check.Equal(SshSessionState.HostUnavailable, s1);
            Check.Equal(SshFailureReason.HostUnavailable, r1);

            var (s2, r2, _) = OpenSshTransport.ClassifyFailure("Host key verification failed.", SshAuthMethod.Password);
            Check.Equal(SshSessionState.HostKeyMismatch, s2);
            Check.Equal(SshFailureReason.HostKeyMismatch, r2);

            var (s3, r3, _) = OpenSshTransport.ClassifyFailure("root@192.168.1.99: Permission denied (publickey).", SshAuthMethod.Password);
            Check.Equal(SshSessionState.AuthenticationFailed, s3);
            Check.Equal(SshFailureReason.UnsupportedAuthMethod, r3);

            var (s4, r4, _) = OpenSshTransport.ClassifyFailure("root@192.168.1.99: Permission denied (publickey,password).", SshAuthMethod.Password);
            Check.Equal(SshSessionState.AuthenticationFailed, s4);
            Check.Equal(SshFailureReason.InvalidCredentials, r4);

            // Non-root SSH account (uid=501 mobile) succeeds auth but reports InsufficientPrivileges for root-only features.
            var devices = new DeviceRegistry();
            devices.RecordSeen("dev-mobile", "iPhone", "Wi-Fi");
            var nonRootTransport = new FakeSshTransport((c, cmd) =>
                new SshCommandResult(true, 0, "501\narm64\nROOTLESS\nAUDIO_CLI_NONE\n", ""));
            var host = new RootedModuleHost(nonRootTransport, devices, new InMemorySshCredentialStore());
            var nonRootReport = await host.ConnectAndProbeCapabilitiesAsync(new SshConnectionConfig
            {
                DeviceId = "dev-mobile",
                Host = "192.168.1.77",
                Username = "mobile",
                AuthMethod = SshAuthMethod.Password,
                Password = "mobile-user-pass",
                PinnedHostKeyLine = "192.168.1.77 ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAITestKey"
            }, ct);

            Check.Equal(SshSessionState.Connected, nonRootReport.SessionState);
            Check.Equal(JailbreakEnvironmentKind.NonRootSsh, nonRootReport.Environment);
            Check.Equal(SshFailureReason.InsufficientPrivileges, nonRootReport.FailureReason);
            Check.True(!nonRootReport.HasRootPrivileges);
            Check.Equal(RootedFeatureStatus.Supported, nonRootReport.Features.First(f => f.Id == "rooted.diagnostics").Status);
            Check.Equal(RootedFeatureStatus.PermissionUnavailable, nonRootReport.Features.First(f => f.Id == "rooted.services").Status);
        });
    }

    private sealed class FakeSshTransport(Func<SshConnectionConfig, string, SshCommandResult> handler) : ISshTransport
    {
        public int Calls { get; private set; }
        public Task<SshCommandResult> ExecuteAllowlistedAsync(SshConnectionConfig config, string remoteCommand, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(handler(config, remoteCommand));
        }
    }
}
