using BackThread.App.Pages;
using BackThread.App.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NativeShellKit.Abstractions.DependencyInjection;
using NativeShellKit.Abstractions.Lifecycle;
using NativeShellKit.Abstractions.Navigation;
using NativeShellKit.Abstractions.Notifications;
using NativeShellKit.Abstractions.Settings;
using NativeShellKit.Windows.SingleInstance;
using NativeShellKit.Windows.Startup;
using Windows.Graphics;
using Windows.UI;

namespace BackThread.App;

public sealed partial class MainWindow : Window
{
    private readonly IThemeService theme;
    private readonly INotificationService notifications;
    private readonly DaemonClient daemon;
    private readonly WindowsStartupService startup;
    private readonly IDiagnosticsService diagnostics;
    private readonly SingleInstanceCoordinator coordinator;

    private readonly Dictionary<string, Func<Page>> routeFactories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> routeAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["settings"] = "advanced",
        ["diagnostics"] = "advanced",
        ["offload"] = "workers",
        ["deck"] = "workers",
        ["rules"] = "workers"
    };

    private string currentRoute = "overview";
    private AppThemeMode currentThemeMode = AppThemeMode.System;
    private bool updatingSelection;

    public MainWindow(IAppHost host, string? initialPage = null)
    {
        InitializeComponent();

        theme = host.Services.GetRequiredService<IThemeService>();
        notifications = host.Services.GetRequiredService<INotificationService>();
        daemon = host.Services.GetRequiredService<DaemonClient>();
        startup = host.Services.GetRequiredService<WindowsStartupService>();
        diagnostics = host.Services.GetRequiredService<IDiagnosticsService>();
        coordinator = host.Services.GetRequiredService<SingleInstanceCoordinator>();

        ConfigureWindowChrome();
        RegisterRoutes();

        RootGrid.ActualThemeChanged += (_, _) => UpdateTitleBarColors();
        notifications.InAppNotificationRaised += OnInAppNotification;
        coordinator.ActivationCommandReceived += OnActivationCommand;

        Closed += (_, _) =>
        {
            notifications.InAppNotificationRaised -= OnInAppNotification;
            coordinator.ActivationCommandReceived -= OnActivationCommand;
        };

        string startRoute = NormalizeRoute(initialPage);
        NavigateTo(startRoute);
    }

    public AppThemeMode CurrentThemeMode => currentThemeMode;

    public void SetThemeMode(AppThemeMode mode)
    {
        currentThemeMode = mode;
        RootGrid.RequestedTheme = mode switch
        {
            AppThemeMode.Light => ElementTheme.Light,
            AppThemeMode.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        try { theme.ApplyTheme(mode); } catch { }
        UpdateTitleBarColors();
    }

    private void ConfigureWindowChrome()
    {
        Title = "BackThread Settings";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        try
        {
            SystemBackdrop = new MicaBackdrop();
        }
        catch
        {
            // Fallback gracefully on Windows 10 or systems without Mica support.
        }

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (hwnd != nint.Zero)
        {
            var appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
            appWindow.Resize(new SizeInt32(1060, 720));
        }

        UpdateTitleBarColors();
    }

    private void UpdateTitleBarColors()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (hwnd == nint.Zero || !AppWindowTitleBar.IsCustomizationSupported())
            return;

        var appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
        var tb = appWindow.TitleBar;
        bool isDark = RootGrid.ActualTheme == ElementTheme.Dark;

        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        tb.ButtonForegroundColor = isDark ? Color.FromArgb(255, 240, 240, 240) : Color.FromArgb(255, 24, 24, 24);
        tb.ButtonHoverForegroundColor = isDark ? Colors.White : Colors.Black;
        tb.ButtonHoverBackgroundColor = isDark ? Color.FromArgb(28, 255, 255, 255) : Color.FromArgb(20, 0, 0, 0);
        tb.ButtonPressedBackgroundColor = isDark ? Color.FromArgb(44, 255, 255, 255) : Color.FromArgb(36, 0, 0, 0);
    }

    private void RegisterRoutes()
    {
        routeFactories["overview"] = () => new OverviewPage(daemon, NavigateTo);
        routeFactories["devices"] = () => new DevicesPairingPage(daemon);
        routeFactories["connection"] = () => new ConnectionPage(daemon, NavigateTo);
        routeFactories["audio"] = () => new AudioPage(daemon);
        routeFactories["media"] = () => new MediaPipPage(daemon);
        routeFactories["notifications"] = () => new NotificationsIntegrationsPage(daemon, notifications);
        routeFactories["workers"] = () => new WorkersRulesPage(daemon);
        routeFactories["advanced"] = () => new AdvancedPage(daemon, startup, diagnostics, () => currentThemeMode, SetThemeMode, Close);
    }

    private string NormalizeRoute(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "overview";
        string key = raw.Trim();
        if (routeAliases.TryGetValue(key, out string? mapped))
            key = mapped;
        return routeFactories.ContainsKey(key) ? key : "overview";
    }

    public void NavigateTo(string route)
    {
        string normalized = NormalizeRoute(route);
        if (!routeFactories.TryGetValue(normalized, out var factory))
            return;

        currentRoute = normalized;
        PageHost.Content = factory();
        SelectNavItem(normalized);
    }

    private void SelectNavItem(string route)
    {
        updatingSelection = true;
        try
        {
            foreach (object item in NavView.MenuItems.Concat(NavView.FooterMenuItems))
            {
                if (item is NavigationViewItem navItem &&
                    navItem.Tag is string tag &&
                    string.Equals(tag, route, StringComparison.OrdinalIgnoreCase))
                {
                    NavView.SelectedItem = navItem;
                    return;
                }
            }
        }
        finally
        {
            updatingSelection = false;
        }
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (updatingSelection)
            return;
        if (args.SelectedItem is NavigationViewItem { Tag: string route } &&
            !string.Equals(route, currentRoute, StringComparison.OrdinalIgnoreCase))
        {
            NavigateTo(route);
        }
    }

    private void OnInAppNotification(object? sender, NotificationRecord record)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            AppNotificationBar.Title = record.Title;
            AppNotificationBar.Message = record.Body;
            AppNotificationBar.Severity = record.Severity switch
            {
                NotificationSeverity.Success => InfoBarSeverity.Success,
                NotificationSeverity.Warning => InfoBarSeverity.Warning,
                NotificationSeverity.Error => InfoBarSeverity.Error,
                _ => InfoBarSeverity.Informational
            };
            AppNotificationBar.IsOpen = true;
        });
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
