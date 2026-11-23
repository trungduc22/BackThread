using BackThread.App.Pages;
using BackThread.App.Services;
using Microsoft.UI.Xaml;
using NativeShellKit.Abstractions.DependencyInjection;
using NativeShellKit.Abstractions.Lifecycle;
using NativeShellKit.Abstractions.Navigation;
using NativeShellKit.Abstractions.Notifications;
using NativeShellKit.Abstractions.Settings;
using NativeShellKit.Updating;
using NativeShellKit.Windows.SingleInstance;
using NativeShellKit.Windows.Startup;
using NativeShellKit.WinUI.Shell;

namespace BackThread.App;

public sealed partial class MainWindow : Window
{
    private readonly INavigationService navigation;
    private readonly IThemeService theme;
    private readonly INotificationService notifications;
    private readonly IShellWindowService windowService;
    private readonly DaemonClient daemon;
    private readonly WindowsStartupService startup;
    private readonly IDiagnosticsService diagnostics;
    private readonly SingleInstanceCoordinator coordinator;
    private readonly UpdateManager updater;
    private readonly IDisposable shellAttachment;

    private readonly Dictionary<string, string> routeAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["settings"] = "advanced",
        ["diagnostics"] = "advanced",
        ["updates"] = "advanced",
        ["offload"] = "workers",
        ["deck"] = "workers",
        ["rules"] = "workers"
    };

    private AppThemeMode currentThemeMode = AppThemeMode.System;

    public MainWindow(IAppHost host, string? initialPage = null)
    {
        InitializeComponent();

        navigation = host.Services.GetRequiredService<INavigationService>();
        theme = host.Services.GetRequiredService<IThemeService>();
        notifications = host.Services.GetRequiredService<INotificationService>();
        windowService = host.Services.GetRequiredService<IShellWindowService>();
        daemon = host.Services.GetRequiredService<DaemonClient>();
        startup = host.Services.GetRequiredService<WindowsStartupService>();
        diagnostics = host.Services.GetRequiredService<IDiagnosticsService>();
        coordinator = host.Services.GetRequiredService<SingleInstanceCoordinator>();
        updater = host.Services.GetRequiredService<UpdateManager>();

        RegisterRoutes();

        shellAttachment = ShellFrame.AttachServices(
            navigation,
            theme,
            notifications,
            windowService,
            window: this,
            appTitle: "BackThread Settings");

        if (windowService is ShellWindowService sws)
        {
            sws.SetSizeConstraints(
                new WindowSizeConstraints(
                    MinWidthDip: 800,
                    MinHeightDip: 560,
                    RecommendedWidthDip: 1060,
                    RecommendedHeightDip: 720),
                resizeToRecommended: true);
        }

        coordinator.ActivationCommandReceived += OnActivationCommand;
        Closed += (_, _) =>
        {
            coordinator.ActivationCommandReceived -= OnActivationCommand;
            shellAttachment.Dispose();
            if (windowService is IDisposable disposableWindowService)
                disposableWindowService.Dispose();
        };

        NavigateTo(initialPage ?? "overview");
        _ = CheckForUpdatesOnStartupAsync();
    }

    public void SetThemeMode(AppThemeMode mode)
    {
        currentThemeMode = mode;
        theme.ApplyTheme(mode);
    }

    private void RegisterRoutes()
    {
        navigation.RegisterRoute(new NavigationRouteDescriptor("overview", "Overview", "\uE80F", () => new OverviewPage(daemon, NavigateTo)));
        navigation.RegisterRoute(new NavigationRouteDescriptor("devices", "Devices", "\uE8EA", () => new DevicesPairingPage(daemon)));
        navigation.RegisterRoute(new NavigationRouteDescriptor("connection", "Connection", "\uE701", () => new ConnectionPage(daemon, NavigateTo)));
        navigation.RegisterRoute(new NavigationRouteDescriptor("audio", "Audio", "\uE767", () => new AudioPage(daemon)));
        navigation.RegisterRoute(new NavigationRouteDescriptor("media", "Media & PiP", "\uE768", () => new MediaPipPage(daemon)));
        navigation.RegisterRoute(new NavigationRouteDescriptor("notifications", "Notifications", "\uEA8F", () => new NotificationsIntegrationsPage(daemon, notifications)));
        navigation.RegisterRoute(new NavigationRouteDescriptor("workers", "Workers & Rules", "\uE90F", () => new WorkersRulesPage(daemon)));
        navigation.RegisterRoute(new NavigationRouteDescriptor("advanced", "Advanced", "\uE713",
            () => new AdvancedPage(daemon, startup, diagnostics, updater, () => currentThemeMode, SetThemeMode, Close),
            IsFooterItem: true));
    }

    public void NavigateTo(string route)
    {
        string key = string.IsNullOrWhiteSpace(route) ? "overview" : route.Trim();
        if (routeAliases.TryGetValue(key, out string? mapped))
            key = mapped;
        if (!navigation.Navigate(key))
            navigation.Navigate("overview");
    }

    private async Task CheckForUpdatesOnStartupAsync()
    {
        try
        {
            await Task.Delay(1500).ConfigureAwait(false);
            var result = await updater.CheckForUpdatesAsync().ConfigureAwait(false);
            if (result.IsUpdateAvailable && result.LatestRelease is not null)
            {
                await notifications.PublishAsync(new AppNotificationRequest(
                    "Update available",
                    $"BackThread v{result.LatestRelease.Version} is available. Open Advanced to download and install.",
                    NotificationSeverity.Info,
                    DeduplicationKey: "startup-update-" + result.LatestRelease.TagName)).ConfigureAwait(false);
            }
        }
        catch
        {
            // Startup update check is strictly non-blocking and silent on offline errors.
        }
    }

    private void OnActivationCommand(string command)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            Activate();
            if (command.StartsWith("--page:", StringComparison.OrdinalIgnoreCase))
            {
                string route = command["--page:".Length..].Trim();
                if (!string.IsNullOrWhiteSpace(route))
                    NavigateTo(route);
            }
        });
    }
}
