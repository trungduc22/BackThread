using System.Diagnostics;
using System.Text;

namespace BackThread.Ssh;

/// <summary>
/// Lightweight OpenSSH-backed privileged transport using Windows' built-in ssh.exe.
/// Supports public-key, SSH-agent, and user-provided password authentication (via SSH_ASKPASS
/// with process-scoped environment variable — never writing passwords to disk or CLI args).
/// Always enforces StrictHostKeyChecking=yes with an isolated pinned known_hosts file.
/// </summary>
public sealed class OpenSshTransport : ISshTransport
{
    private const string AskPassEnvVar = "BT_SSH_ASKPASS_SECRET";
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
            return new SshCommandResult(false, -1, "", "", SshSessionState.PermissionUnavailable,
                "Empty SSH operation rejected.", SshFailureReason.ConfigurationError);

        if (!File.Exists(_sshExecutable))
            return new SshCommandResult(false, -1, "", "", SshSessionState.HostUnavailable,
                "OpenSSH client (ssh.exe) is not installed on this host.", SshFailureReason.HostUnavailable);

        if (config.AuthMethod == SshAuthMethod.PublicKey && !File.Exists(config.PrivateKeyPath))
            return new SshCommandResult(false, -1, "", "", SshSessionState.AuthenticationFailed,
                "Configured SSH private key file does not exist.", SshFailureReason.ConfigurationError);

        string tempKnownHosts = Path.Combine(Path.GetTempPath(), $"bt-kh-{Guid.NewGuid():N}.txt");
        string? tempAskPass = null;
        try
        {
            await File.WriteAllTextAsync(tempKnownHosts, config.PinnedHostKeyLine.Trim() + "\n", ct).ConfigureAwait(false);

            var psi = new ProcessStartInfo
            {
                FileName = _sshExecutable,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true
            };

            int timeoutSec = Math.Clamp((int)Math.Ceiling(config.ConnectTimeout.TotalSeconds), 2, 30);
            psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("StrictHostKeyChecking=yes");
            psi.ArgumentList.Add("-o"); psi.ArgumentList.Add($"UserKnownHostsFile={tempKnownHosts}");
            psi.ArgumentList.Add("-o"); psi.ArgumentList.Add($"ConnectTimeout={timeoutSec}");
            psi.ArgumentList.Add("-p"); psi.ArgumentList.Add(config.Port.ToString());

            if (config.AuthMethod == SshAuthMethod.Password)
            {
                // Password auth: explicitly disable BatchMode and supply the user's password via SSH_ASKPASS
                // from a child-process-only environment variable (never on the command line or on disk).
                psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("BatchMode=no");
                psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("NumberOfPasswordPrompts=1");
                psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("PubkeyAuthentication=no");
                psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("PreferredAuthentications=password,keyboard-interactive");

                tempAskPass = CreateAskPassHelper();
                psi.Environment["SSH_ASKPASS"] = tempAskPass;
                psi.Environment["SSH_ASKPASS_REQUIRE"] = "force";
                psi.Environment["DISPLAY"] = "backthread:0";
                psi.Environment[AskPassEnvVar] = config.Password ?? string.Empty;
            }
            else
            {
                psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("BatchMode=yes");
                psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("NumberOfPasswordPrompts=0");
                if (config.AuthMethod == SshAuthMethod.PublicKey && !string.IsNullOrWhiteSpace(config.PrivateKeyPath))
                {
                    psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("IdentitiesOnly=yes");
                    psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(config.PrivateKeyPath);
                }
            }

            psi.ArgumentList.Add($"{config.Username.Trim()}@{config.Host.Trim()}");
            psi.ArgumentList.Add(remoteCommand);

            using var proc = Process.Start(psi);
            if (proc is null)
                return new SshCommandResult(false, -1, "", "", SshSessionState.HostUnavailable,
                    "Failed to start OpenSSH client process.", SshFailureReason.HostUnavailable);

            proc.StandardInput.Close();

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(config.ConnectTimeout + TimeSpan.FromSeconds(10));

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(linked.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(linked.Token);
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);

            if (proc.ExitCode == 0)
                return new SshCommandResult(true, 0, stdout, SanitizeDiagnostic(stderr, config), SshSessionState.Connected, "OK", SshFailureReason.None);

            var (state, reason, explanation) = ClassifyFailure(stderr, config.AuthMethod);
            string safeErr = SanitizeDiagnostic(stderr, config);
            string diag = string.IsNullOrWhiteSpace(safeErr) ? explanation : $"{explanation} ({safeErr})";
            return new SshCommandResult(false, proc.ExitCode, stdout, safeErr, state, diag, reason);
        }
        catch (OperationCanceledException)
        {
            return new SshCommandResult(false, -1, "", "", SshSessionState.HostUnavailable,
                "SSH connection timed out or was cancelled.", SshFailureReason.HostUnavailable);
        }
        finally
        {
            try { if (File.Exists(tempKnownHosts)) File.Delete(tempKnownHosts); } catch { }
            try { if (tempAskPass is not null && File.Exists(tempAskPass)) File.Delete(tempAskPass); } catch { }
        }
    }

    /// <summary>
    /// Classifies OpenSSH stderr into distinct failure reasons without falsely assuming
    /// the user changed their password.
    /// </summary>
    public static (SshSessionState State, SshFailureReason Reason, string Explanation) ClassifyFailure(
        string stderr,
        SshAuthMethod authMethod = SshAuthMethod.PublicKey)
    {
        if (string.IsNullOrWhiteSpace(stderr))
            return (SshSessionState.HostUnavailable, SshFailureReason.HostUnavailable, "SSH server did not respond.");

        if (stderr.Contains("REMOTE HOST IDENTIFICATION HAS CHANGED", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("Host key verification failed", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("No matching host key", StringComparison.OrdinalIgnoreCase))
        {
            return (SshSessionState.HostKeyMismatch, SshFailureReason.HostKeyMismatch,
                "SSH host-key verification failed: server identity does not match the pinned host key.");
        }

        if (stderr.Contains("Connection refused", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("Connection timed out", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("No route to host", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("Network is unreachable", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("Could not resolve hostname", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("Connection reset", StringComparison.OrdinalIgnoreCase))
        {
            return (SshSessionState.HostUnavailable, SshFailureReason.HostUnavailable,
                "SSH server is unavailable or unreachable at the configured host and port.");
        }

        // Distinguish server-disabled auth method from invalid credentials.
        if (authMethod == SshAuthMethod.Password &&
            stderr.Contains("Permission denied (publickey)", StringComparison.OrdinalIgnoreCase))
        {
            return (SshSessionState.AuthenticationFailed, SshFailureReason.UnsupportedAuthMethod,
                "The SSH server only accepts public-key authentication; password authentication is not enabled on the server.");
        }

        if (authMethod == SshAuthMethod.PublicKey &&
            stderr.Contains("Permission denied (password", StringComparison.OrdinalIgnoreCase) &&
            !stderr.Contains("publickey", StringComparison.OrdinalIgnoreCase))
        {
            return (SshSessionState.AuthenticationFailed, SshFailureReason.UnsupportedAuthMethod,
                "The SSH server does not accept public-key authentication; use password authentication or authorize your public key.");
        }

        if (stderr.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("Too many authentication failures", StringComparison.OrdinalIgnoreCase))
        {
            return (SshSessionState.AuthenticationFailed, SshFailureReason.InvalidCredentials,
                "SSH authentication was rejected by the server. Check the configured username, authentication method, and credentials.");
        }

        return (SshSessionState.HostUnavailable, SshFailureReason.HostUnavailable,
            "SSH connection failed.");
    }

    /// <summary>
    /// Builds the OpenSSH argument list for testing and verification of password vs key flags.
    /// </summary>
    public static IReadOnlyList<string> BuildArgumentsForTest(SshConnectionConfig config, string knownHostsPath, string remoteCommand)
    {
        var args = new List<string>
        {
            "-o", "StrictHostKeyChecking=yes",
            "-o", $"UserKnownHostsFile={knownHostsPath}",
            "-o", $"ConnectTimeout={Math.Clamp((int)Math.Ceiling(config.ConnectTimeout.TotalSeconds), 2, 30)}",
            "-p", config.Port.ToString()
        };

        if (config.AuthMethod == SshAuthMethod.Password)
        {
            args.AddRange(["-o", "BatchMode=no", "-o", "NumberOfPasswordPrompts=1", "-o", "PubkeyAuthentication=no", "-o", "PreferredAuthentications=password,keyboard-interactive"]);
        }
        else
        {
            args.AddRange(["-o", "BatchMode=yes", "-o", "NumberOfPasswordPrompts=0"]);
            if (config.AuthMethod == SshAuthMethod.PublicKey && !string.IsNullOrWhiteSpace(config.PrivateKeyPath))
                args.AddRange(["-o", "IdentitiesOnly=yes", "-i", config.PrivateKeyPath]);
        }

        args.Add($"{config.Username.Trim()}@{config.Host.Trim()}");
        args.Add(remoteCommand);
        return args;
    }

    private static string CreateAskPassHelper()
    {
        if (OperatingSystem.IsWindows())
        {
            string path = Path.Combine(Path.GetTempPath(), $"bt-askpass-{Guid.NewGuid():N}.cmd");
            // Never writes password bytes to disk — echoes only the child-process-only env var.
            string script = $"@echo off\r\nsetlocal EnableDelayedExpansion\r\necho(!{AskPassEnvVar}!\r\n";
            File.WriteAllText(path, script, Encoding.ASCII);
            return path;
        }
        else
        {
            string path = Path.Combine(Path.GetTempPath(), $"bt-askpass-{Guid.NewGuid():N}.sh");
            File.WriteAllText(path, $"#!/bin/sh\nprintf '%s\\n' \"${AskPassEnvVar}\"\n", Encoding.ASCII);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }
    }

    private static string SanitizeDiagnostic(string stderr, SshConnectionConfig config)
    {
        string clean = (stderr ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(config.PrivateKeyPath))
            clean = clean.Replace(config.PrivateKeyPath, "<redacted-key-path>", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(config.Password))
            clean = clean.Replace(config.Password, "<redacted-secret>", StringComparison.Ordinal);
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
