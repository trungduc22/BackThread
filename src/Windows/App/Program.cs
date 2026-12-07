using System.Runtime.InteropServices;
using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using NativeShellKit.Abstractions.DependencyInjection;
using NativeShellKit.Abstractions.Identity;
using NativeShellKit.Communication;
using NativeShellKit.Diagnostics;
using NativeShellKit.Hosting.Hosting;
using NativeShellKit.Notifications;
using NativeShellKit.Security;
using NativeShellKit.Updating;
using NativeShellKit.Windows;
using NativeShellKit.Windows.SingleInstance;
using NativeShellKit.Windows.Startup;
using NativeShellKit.WinUI;
using NativeShellKit.WinUI.Shell;
using WinRT;

namespace BackThread.App;

public static partial class Program
{
    public static int Main(string[] args)
    {
        if (args.Contains("--self-test", StringComparer.Ordinal))
            return HeadlessSelfTest.Run(args.Contains("--require-native-aot", StringComparer.Ordinal));

        // COM initialization on an STA can create a message-only HWND. Keep it on the GUI path.
        // Non-AOT CoreCLR defaults the entry thread to MTA before Main; fall back to a dedicated STA thread.
        int hr = CoInitializeEx(0, 0x2);
        if (hr == unchecked((int)0x80010106))
        {
            int exitCode = 0;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo? captured = null;
            var sta = new Thread(() =>
            {
                try { exitCode = RunDashboard(args); }
                catch (Exception ex) { captured = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();
            captured?.Throw();
            return exitCode;
        }
        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr);
        try
        {
            return RunDashboard(args);
        }
        finally
        {
            CoUninitialize();
        }
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint flags);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

#if BACKTHREAD_PORTABLE
    [LibraryImport("Microsoft.WindowsAppRuntime.dll", EntryPoint = "WindowsAppRuntime_EnsureIsLoaded")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    private static partial int EnsurePortableRuntimeLoaded();
#endif

    private static int RunDashboard(string[] args)
    {
        // Run the 2.7.0 bootstrappers only for the interactive entry point.
#if BACKTHREAD_PORTABLE
        Environment.SetEnvironmentVariable("MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY", AppContext.BaseDirectory);
        Environment.SetEnvironmentVariable("MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY_PID",
            Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Marshal.ThrowExceptionForHR(EnsurePortableRuntimeLoaded());
#else
        Microsoft.Windows.ApplicationModel.DynamicDependency.BootstrapCS.AutoInitialize.AccessWindowsAppSDK();
#endif
        string? initialPage = ParseArg(args, "--page");
        var identity = DaemonContract.CreateIdentity();
        identity.EnsureDirectoriesExist();

        var coordinator = new SingleInstanceCoordinator(
            identity,
            DaemonContract.AppMutexName,
            DaemonContract.AppActivationPipe);

        try
        {
            if (!coordinator.TryAcquirePrimaryInstance())
            {
                string cmd = string.IsNullOrWhiteSpace(initialPage) ? "--activate" : "--page:" + initialPage;
                coordinator.SignalExistingPrimaryInstanceAsync(cmd).GetAwaiter().GetResult();
                return 0;
            }

            var host = NativeShellHostBuilder.Create(identity, args)
                .AddWinUiShell()
                .AddUnifiedNotifications()
                .ConfigureServices(services =>
                {
                    services.AddWindowsServices(new Win32RegistryStartupBackend());
                    services.AddSingleton(coordinator);
                    services.AddCommunicationServices();
                    services.AddSecurityAndDiagnostics();
                    services.AddSingleton(new LocalizationService());
                    services.AddSingleton(sp => new DaemonClient(sp.GetRequiredService<AppIdentity>()));
                    services.AddSingleton(_ => new UpdateManager(new UpdateOptions
                    {
                        RepositoryOwner = "trungduc22",
                        RepositoryName = "BackThread",
                        CurrentVersion = ResolveInstalledVersion(),
                        Channel = UpdateChannel.Preview,
                        Architecture = "x64",
                        AssetNamePattern = "BackThread-Setup-x64.exe",
                        InstallerKind = UpdateInstallerKind.InnoSetup,
                        RequireChecksum = true
                    }));
                })
                .Build();

            try
            {
                ComWrappersSupport.InitializeComWrappers();
                NativeShellApplication.ConfigureXaml();
                Application.Start(callbackParams =>
                {
                    SynchronizationContext.SetSynchronizationContext(
                        new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                    _ = new App(host, initialPage);
                });
                host.StopAsync().GetAwaiter().GetResult();
                return 0;
            }
            finally
            {
                host.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        finally
        {
            coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static string ResolveInstalledVersion()
    {
        var asm = typeof(Program).Assembly;
        string? info = System.Reflection.CustomAttributeExtensions
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(asm)?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+');
            string clean = plus > 0 ? info[..plus] : info;
            if (SemanticVersion.TryParse(clean, out _))
                return clean;
        }
        return asm.GetName().Version?.ToString(3) ?? "0.3.0-preview.11";
    }

    private static string? ParseArg(string[] args, string name)
    {
        int i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
