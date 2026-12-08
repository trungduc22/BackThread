using System.Diagnostics;
using System.Runtime.CompilerServices;
using LopitanCore.Abstractions;
using LopitanCore.Ipc;
using BackThread.Desktop;
using BackThread.Audio;
using BackThread.Transport;
using BackThread.Host;
using BackThread.Media;
using NativeShellKit.Abstractions.Identity;
using NativeShellKit.Security;
using NativeShellKit.Tray;
using NativeShellKit.Windows.SingleInstance;

namespace BackThread.Daemon;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--integration-test-host", StringComparer.OrdinalIgnoreCase))
            return await IntegrationTestHost.RunAsync(Value(args, "--data-directory"),
                args.Contains("--seed-notification", StringComparer.OrdinalIgnoreCase),
                Value(args, "--sense-fixture")).ConfigureAwait(false);
        if (args.Contains("--seed-notification", StringComparer.OrdinalIgnoreCase))
            return 2;
        if (args.Contains("--smoke-test", StringComparer.OrdinalIgnoreCase))
            return await SmokeTest.RunAsync(Console.Out, args.Contains("--require-native-aot", StringComparer.Ordinal)).ConfigureAwait(false);
        if (args.Contains("--audio-probe", StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                int seconds = int.TryParse(Value(args, "--seconds"), out int chosen) ? Math.Clamp(chosen, 2, 600) : 2;
                var result = await LoopbackDiagnostics.ProbeAsync(CancellationToken.None, TimeSpan.FromSeconds(seconds)).ConfigureAwait(false);
                Console.WriteLine(WireJson.String(result));
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.ToString());
                return 1;
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("BackThread.Daemon runs on Windows. Use --smoke-test to verify the IPC layer on other platforms.");
            return 2;
        }

        string? dataDirectory = Value(args, "--data-directory") is { } directory ? Path.GetFullPath(directory) : null;
        var identity = DaemonContract.CreateIdentity(dataDirectory);
        string instanceSuffix = ControlPipe.InstanceSuffix(dataDirectory);
        string? readyFile = Value(args, "--ready-file");
        bool requestStop = args.Contains("--control-stop", StringComparer.OrdinalIgnoreCase);
        if ((readyFile is not null || requestStop) && dataDirectory is null)
        {
            Console.Error.WriteLine("--ready-file and --control-stop require an isolated --data-directory.");
            return 2;
        }
        if (readyFile is not null)
            readyFile = Path.GetFullPath(readyFile);
        string pipeName = ControlPipe.GetName(identity, instanceSuffix);
        if (requestStop)
        {
            var client = new NamedPipeTaskExecutor("backthread-cli", "BackThread CLI", pipeName,
                [DaemonOperations.DaemonShutdown], authenticator: ControlPipe.CreateAuthenticator(identity));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var result = await client.ExecuteAsync(ControlPipe.Request(DaemonOperations.DaemonShutdown, "{}"), null, deadline.Token);
            return result.State == TaskExecutionState.Completed ? 0 : 1;
        }

        await using var coordinator = new SingleInstanceCoordinator(identity,
            DaemonContract.DaemonMutexName + instanceSuffix, DaemonContract.DaemonActivationPipe + instanceSuffix);
        bool openDashboard = args.Any(a => string.Equals(a, "--open-dashboard", StringComparison.OrdinalIgnoreCase));
        if (!coordinator.TryAcquirePrimaryInstance())
        {
            await coordinator.SignalExistingPrimaryInstanceAsync(openDashboard ? "open-dashboard" : "ping").ConfigureAwait(false);
            return 0;
        }

        var log = new DaemonLog();
        try
        {
            identity.EnsureDirectoriesExist();
            string configPath = ResolveConfigPath(Value(args, "--config"), identity, dataDirectory is not null);
            // Resolve relative key paths against the project directory used by existing configurations.
            string? projectRoot = Path.GetDirectoryName(Path.GetDirectoryName(configPath));
            if (!string.IsNullOrEmpty(projectRoot))
                Directory.SetCurrentDirectory(projectRoot);

            var config = HostConfig.Load(configPath);
            if (args.Any(a => string.Equals(a, "--hiberdesk", StringComparison.OrdinalIgnoreCase)))
                config = config with { EnableHiberDeskBridge = true };
            string keySource = await SessionKeyGuard.EnsureAsync(config.KeyFile, new DpapiSecretStore(identity)).ConfigureAwait(false);
            log.Write($"Config: {configPath} (session key: {keySource})");

            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

            using var runtime = new HostRuntime(config, dataDirectory: dataDirectory);
            runtime.Log += log.Write;
            runtime.OnOpenDashboardPageRequested = page => DashboardLauncher.Open(log, page);
            var auth = ControlPipe.CreateAuthenticator(identity);
            await using var ipc = new DaemonIpcHost(identity, auth, runtime, log, () => stop.Cancel(), pipeName,
                serveCanonical: dataDirectory is null);
            ipc.Start();
            log.Write($"IPC listening on pipe {ipc.PipeName} ({ipc.AllowedOperations.Count} allowlisted operations)");

            coordinator.ActivationCommandReceived += command =>
            {
                if (command.Contains("dashboard", StringComparison.OrdinalIgnoreCase))
                    DashboardLauncher.Open(log);
            };

            using var trayWindow = args.Any(a => string.Equals(a, "--no-tray", StringComparison.OrdinalIgnoreCase))
                ? null
                : new TrayMessageWindow();
            if (trayWindow is not null)
            {
                try
                {
                    await trayWindow.StartAsync(hwnd => CreateTray(identity, hwnd, trayWindow, log, stop)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    log.Write("Tray unavailable (daemon keeps running headless): " + ex.Message);
                }
            }

            if (openDashboard)
                DashboardLauncher.Open(log);

            try
            {
                Task run = runtime.RunAsync(stop.Token);
                if (readyFile is not null)
                {
                    string pending = readyFile + ".tmp";
                    File.WriteAllText(pending, WireJson.String(WireJson.Object(
                        ("pid", Environment.ProcessId),
                        ("utc", DateTimeOffset.UtcNow.ToString("O")),
                        ("nativeAot", !RuntimeFeature.IsDynamicCodeSupported))));
                    File.Move(pending, readyFile, overwrite: true);
                }
                await run.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            log.Write("Daemon stopped");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
            log.Write("Fatal: " + ex.Message);
            return 1;
        }
    }

    private static Action? CreateTray(AppIdentity identity, nint hwnd, TrayMessageWindow window, DaemonLog log, CancellationTokenSource stop)
    {
        var tray = new NativeTrayService(identity) { MinimizeToTrayOnClose = false };
        tray.SetMenuItems(
        [
            new TrayMenuItem(1, "Open Dashboard", () => DashboardLauncher.Open(log)),
            new TrayMenuItem(99, "Exit BackThread", () =>
            {
                tray.RequestFullExit();
                stop.Cancel();
            })
        ]);

        // Left-click restores the owner window inside NativeTrayService; keep the owner hidden and open the dashboard instead.
        tray.RestoreRequested += (_, _) =>
        {
            window.Hide();
            DashboardLauncher.Open(log);
        };

        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "backthread.ico");
        if (!tray.Initialize(hwnd, iconPath))
            log.Write("Tray icon not added: " + (tray.LastTrayError ?? "unknown error"));
        return tray.Dispose;
    }

    internal static string ResolveConfigPath(string? explicitPath, AppIdentity identity, bool isolated)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Path.GetFullPath(explicitPath);

        string beside = Path.Combine(AppContext.BaseDirectory, "config", "local.json");
        if (!isolated && File.Exists(beside))
            return beside;

        string userConfigDir = Path.Combine(identity.DataDirectory, "config");
        string userConfig = Path.Combine(userConfigDir, "local.json");
        if (!File.Exists(userConfig))
        {
            Directory.CreateDirectory(userConfigDir);
            // Safe first-run defaults: USB first with on-demand Wi-Fi pairing; the LAN listener only opens when pairing starts.
            var defaults = new HostConfig
            {
                KeyFile = Path.Combine(userConfigDir, "session.key"),
                Transport = "auto",
                Lan = new LanConfig { Enabled = false },
                AudioOutputMode = AudioOutputMode.Both,
                CollectWindowsNotifications = true,
                HideSensitive = false
            };
            File.WriteAllText(userConfig, WireJson.String(defaults));
        }
        return userConfig;
    }

    private static string? Value(string[] args, string name)
    {
        int i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}

/// <summary>Spawns the on-demand WinUI dashboard (it exits completely when its window closes).</summary>
internal static class DashboardLauncher
{
    private static long lastLaunchTicks;

    public static void Open(DaemonLog log, string? page = null)
    {
        // Debounce double-clicks; the dashboard is single-instance and re-activates itself anyway.
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref lastLaunchTicks) < 1500)
            return;
        Interlocked.Exchange(ref lastLaunchTicks, now);

        string? exe = DaemonContract.ResolveSibling(DaemonContract.AppExecutableName, DaemonContract.AppPathEnvironmentVariable);
        if (exe is null)
        {
            log.Write($"Dashboard not found next to the daemon (set {DaemonContract.AppPathEnvironmentVariable} to BackThread.App.exe)");
            return;
        }

        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
            if (!string.IsNullOrWhiteSpace(page))
            {
                start.ArgumentList.Add("--page");
                start.ArgumentList.Add(page);
            }
            using var _ = Process.Start(start);
        }
        catch (Exception ex)
        {
            log.Write("Failed to open dashboard: " + ex.Message);
        }
    }
}
