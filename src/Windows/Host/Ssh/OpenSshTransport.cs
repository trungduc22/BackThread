using System.Diagnostics;

namespace BackThread.Ssh;

/// <summary>
/// Lightweight OpenSSH-backed privileged transport using Windows' built-in ssh.exe.
/// Enforces StrictHostKeyChecking=yes with an isolated pinned known_hosts file, BatchMode=yes
/// (no interactive password guessing or default passwords), and ArgumentList invocation.
/// </summary>
public sealed class OpenSshTransport : ISshTransport
{
    private readonly string _sshExecutable;

    public OpenSshTransport(string? sshExecutable = null)
    {
        _sshExecutable = string.IsNullOrWhiteSpace(sshExecutable) ? ResolveSshExecutable() : sshExecutable;
    }

    public async Task<SshCommandResult> ExecuteAllowlistedAsync(
        SshConnectionConfig config,
        string remoteCommand,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();

        if (string.IsNullOrWhiteSpace(remoteCommand))
            return new SshCommandResult(false, -1, "", "", SshSessionState.PermissionUnavailable, "Empty SSH operation rejected.");

        if (!File.Exists(_sshExecutable))
            return new SshCommandResult(false, -1, "", "", SshSessionState.Disconnected, "OpenSSH client (ssh.exe) is not installed on this host.");

        if (config.AuthMethod == SshAuthMethod.PublicKey && !File.Exists(config.PrivateKeyPath))
            return new SshCommandResult(false, -1, "", "", SshSessionState.AuthenticationFailed, "Configured SSH private key file does not exist.");

        string tempKnownHosts = Path.Combine(Path.GetTempPath(), $"bt-kh-{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(tempKnownHosts, config.PinnedHostKeyLine.Trim() + "\n", ct).ConfigureAwait(false);

            var psi = new ProcessStartInfo
            {
                FileName = _sshExecutable,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            int timeoutSec = Math.Clamp((int)Math.Ceiling(config.ConnectTimeout.TotalSeconds), 2, 30);
            psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("BatchMode=yes");
            psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("StrictHostKeyChecking=yes");
            psi.ArgumentList.Add("-o"); psi.ArgumentList.Add($"UserKnownHostsFile={tempKnownHosts}");
            psi.ArgumentList.Add("-o"); psi.ArgumentList.Add($"ConnectTimeout={timeoutSec}");
            psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("NumberOfPasswordPrompts=0");
            psi.ArgumentList.Add("-p"); psi.ArgumentList.Add(config.Port.ToString());

            if (config.AuthMethod == SshAuthMethod.PublicKey && !string.IsNullOrWhiteSpace(config.PrivateKeyPath))
            {
                psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("IdentitiesOnly=yes");
                psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(config.PrivateKeyPath);
            }

            psi.ArgumentList.Add($"{config.Username.Trim()}@{config.Host.Trim()}");
            psi.ArgumentList.Add(remoteCommand);

            using var proc = Process.Start(psi);
            if (proc is null)
                return new SshCommandResult(false, -1, "", "", SshSessionState.Disconnected, "Failed to start OpenSSH client process.");

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(config.ConnectTimeout + TimeSpan.FromSeconds(10));

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(linked.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(linked.Token);
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);

            if (proc.ExitCode == 0)
                return new SshCommandResult(true, 0, stdout, stderr, SshSessionState.Connected, "OK");

            var state = ClassifyFailure(stderr);
            string safeDiag = SanitizeDiagnostic(stderr, config);
            return new SshCommandResult(false, proc.ExitCode, stdout, safeDiag, state, safeDiag);
        }
        catch (OperationCanceledException)
        {
            return new SshCommandResult(false, -1, "", "", SshSessionState.Disconnected, "SSH operation timed out or was cancelled.");
        }
        finally
        {
            try { if (File.Exists(tempKnownHosts)) File.Delete(tempKnownHosts); } catch { }
        }
    }

    public static SshSessionState ClassifyFailure(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
            return SshSessionState.Disconnected;
        if (stderr.Contains("REMOTE HOST IDENTIFICATION HAS CHANGED", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("Host key verification failed", StringComparison.OrdinalIgnoreCase))
            return SshSessionState.HostKeyMismatch;
        if (stderr.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase))
            return SshSessionState.AuthenticationFailed;
        return SshSessionState.Disconnected;
    }

    private static string SanitizeDiagnostic(string stderr, SshConnectionConfig config)
    {
        string clean = (stderr ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(config.PrivateKeyPath))
            clean = clean.Replace(config.PrivateKeyPath, "<redacted-key-path>", StringComparison.OrdinalIgnoreCase);
        return clean.Length > 300 ? clean[..300] + "…" : clean;
    }

    private static string ResolveSshExecutable()
    {
        if (OperatingSystem.IsWindows())
        {
            string sysSsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "ssh.exe");
            if (File.Exists(sysSsh)) return sysSsh;
            return "ssh.exe";
        }
        return "/usr/bin/ssh";
    }
}
