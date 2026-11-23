using System.Runtime.InteropServices;
using BackThread.App.Pages;
using BackThread.App.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NativeShellKit.Abstractions.DependencyInjection;
using NativeShellKit.Abstractions.Lifecycle;
using NativeShellKit.Abstractions.Navigation;
using NativeShellKit.Abstractions.Notifications;
using NativeShellKit.Abstractions.Settings;
using NativeShellKit.Windows.SingleInstance;
using NativeShellKit.Windows.Startup;
using Windows.Graphics;

namespace BackThread.App;

public sealed partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;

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

        RootGrid.ActualThemeChanged += (_, _) => UpdateNativeTitleBarTheme();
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
        UpdateNativeTitleBarTheme();
    }

    private void ConfigureWindowChrome()
    {
        // Use the standard OS-managed title bar (ExtendsContentIntoTitleBar = false) for zero-lag
        // native Win32 dragging, native Snap, and zero DWM top-border seam on Windows 10 & 11.
        Title = "BackThread Settings";
        ExtendsContentIntoTitleBar = false;

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (hwnd != nint.Zero)
        {
            uint dpi = GetDpiForWindow(hwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            int width = (int)Math.Round(1060 * scale);
            int height = (int)Math.Round(720 * scale);

            var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWindow = AppWindow.GetFromWindowId(windowId);
            var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
            if (displayArea is not null)
            {
                width = Math.Min(width, Math.Max(700, displayArea.WorkArea.Width - 60));
                height = Math.Min(height, Math.Max(500, displayArea.WorkArea.Height - 60));
            }
            appWindow.Resize(new SizeInt32(width, height));
        }

        UpdateNativeTitleBarTheme();
    }

    private void UpdateNativeTitleBarTheme()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (hwnd == nint.Zero)
            return;

        int useDark = RootGrid.ActualTheme == ElementTheme.Dark ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));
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

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
}
