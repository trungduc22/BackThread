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
