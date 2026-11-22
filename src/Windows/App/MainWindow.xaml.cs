using BackThread.App.Pages;
using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using NativeShellKit.Abstractions.DependencyInjection;
using NativeShellKit.Abstractions.Lifecycle;
using NativeShellKit.Abstractions.Navigation;
using NativeShellKit.Abstractions.Notifications;
using NativeShellKit.Abstractions.Settings;
using NativeShellKit.DesignSystem.Controls;
using NativeShellKit.Windows.SingleInstance;
using NativeShellKit.Windows.Startup;
using NativeShellKit.WinUI.Shell;
using NativeShellKit.WinUI.Theming;
using Windows.Graphics;
using Windows.UI;

namespace BackThread.App;

public sealed partial class MainWindow : Window
{
    private readonly IAppHost host;
    private readonly IThemeService theme;
    private readonly INotificationService notifications;
    private readonly IShellWindowService windowService;
    private readonly DaemonClient daemon;
    private readonly WindowsStartupService startup;
    private readonly IDiagnosticsService diagnostics;
    private readonly SingleInstanceCoordinator coordinator;

    private readonly Dictionary<string, (string Title, string Glyph, Func<Page> Factory)> routes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Button> drawerButtons = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer statusTimer;

    private string currentRoute = "media";
    private bool drawerOpen;

    public MainWindow(IAppHost host, string? initialPage = null)
    {
        this.host = host;
        InitializeComponent();

        theme = host.Services.GetRequiredService<IThemeService>();
        notifications = host.Services.GetRequiredService<INotificationService>();
        windowService = host.Services.GetRequiredService<IShellWindowService>();
        daemon = host.Services.GetRequiredService<DaemonClient>();
        startup = host.Services.GetRequiredService<WindowsStartupService>();
        diagnostics = host.Services.GetRequiredService<IDiagnosticsService>();
        coordinator = host.Services.GetRequiredService<SingleInstanceCoordinator>();

        ConfigureWindowChrome();
        RegisterRoutes();
        BuildDrawerMenu();

        notifications.InAppNotificationRaised += (_, record) =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                var banner = new NotificationBannerControl();
                banner.Show(record);
                banner.Dismissed += (_, _) => BannerHost.Content = null;
                BannerHost.Content = banner;
            });
        };

        coordinator.ActivationCommandReceived += OnActivationCommand;
        RootGrid.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Escape && drawerOpen)
            {
                SetDrawerOpen(false);
                e.Handled = true;
            }
        };

        statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        statusTimer.Tick += async (_, _) => await RefreshStatusPillAsync();

        Closed += (_, _) =>
        {
            statusTimer.Stop();
            coordinator.ActivationCommandReceived -= OnActivationCommand;
        };

        string startRoute = !string.IsNullOrWhiteSpace(initialPage) && routes.ContainsKey(initialPage)
            ? initialPage
            : "media";
        NavigateTo(startRoute);
        statusTimer.Start();
        _ = RefreshStatusPillAsync();
    }

    private void ConfigureWindowChrome()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragStrip);

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (hwnd != nint.Zero)
        {
            var appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
            appWindow.Resize(new SizeInt32(1140, 720));
            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                var tb = appWindow.TitleBar;
                tb.ButtonBackgroundColor = Colors.Transparent;
                tb.ButtonInactiveBackgroundColor = Colors.Transparent;
                tb.ButtonForegroundColor = Color.FromArgb(220, 240, 244, 250);
                tb.ButtonHoverBackgroundColor = Color.FromArgb(40, 255, 255, 255);
                tb.ButtonHoverForegroundColor = Colors.White;
            }
        }
    }

    private void RegisterRoutes()
    {
        routes["media"] = ("Now Playing", "\uE8D6", () =>
        {
            var page = new MediaAudioPage(daemon);
            page.AmbientDimChanged += OnMediaAmbientDimChanged;
            return page;
        });
        routes["overview"] = ("Overview", "\uE80F", () => new OverviewPage(daemon));
        routes["devices"] = ("Devices & Pairing", "\uE8EA", () => new DevicesPairingPage(daemon));
        routes["offload"] = ("Offload & Eco", "\uE950", () => new OffloadEcoPage(daemon));
        routes["deck"] = ("Deck & Rules", "\uE9F5", () => new ControlDeckRulesPage(daemon));
        routes["notifications"] = ("Notifications & Dev", "\uEA8F", () => new NotificationsIntegrationsPage(daemon, notifications));
        routes["settings"] = ("Diagnostics & Settings", "\uE713", () => new DiagnosticsSettingsPage(daemon, startup, theme, diagnostics, Close));
    }

    private void BuildDrawerMenu()
    {
        DrawerNavList.Children.Clear();
        drawerButtons.Clear();

        foreach (string key in new[] { "media", "overview", "devices", "offload", "deck", "notifications" })
        {
            var (title, glyph, _) = routes[key];
            var btn = new Button
            {
                Tag = key,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Height = 42,
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 12,
                    Children =
                    {
                        new FontIcon { Glyph = glyph, FontSize = 15, Foreground = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255)) },
                        new TextBlock { Text = title, FontSize = 13.5, FontWeight = Microsoft.UI.Text.FontWeights.Medium, Foreground = new SolidColorBrush(Color.FromArgb(240, 255, 255, 255)), VerticalAlignment = VerticalAlignment.Center }
                    }
                }
            };
            btn.Click += OnDrawerNavClick;
            DrawerNavList.Children.Add(btn);
            drawerButtons[key] = btn;
        }
        drawerButtons["settings"] = DrawerSettingsButton;
    }

    private void NavigateTo(string route)
    {
        if (!routes.TryGetValue(route, out var entry))
            return;

        currentRoute = route;
        bool isFullBleedMedia = string.Equals(route, "media", StringComparison.OrdinalIgnoreCase);

        var page = entry.Factory();
        if (!isFullBleedMedia)
        {
            page.Margin = new Thickness(0, 52, 0, 0);
        }
        PageHost.Content = page;

        // Restore chrome brightness on utility pages
        if (!isFullBleedMedia)
        {
            TopLeftChrome.Opacity = 1.0;
        }

        foreach (var (key, btn) in drawerButtons)
        {
            bool active = string.Equals(key, route, StringComparison.OrdinalIgnoreCase);
            btn.Background = active
                ? new SolidColorBrush(Color.FromArgb(52, 61, 214, 198))
                : new SolidColorBrush(Colors.Transparent);
        }

        UpdateStatusPillTitle();
    }

    private void OnMediaAmbientDimChanged(bool dimmed)
    {
        if (!string.Equals(currentRoute, "media", StringComparison.OrdinalIgnoreCase))
            return;

        var anim = new DoubleAnimation
        {
            To = dimmed ? 0.38 : 0.96,
            Duration = new Duration(TimeSpan.FromSeconds(dimmed ? 1.0 : 0.35)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };
        var sb = new Storyboard();
        Storyboard.SetTarget(anim, TopLeftChrome);
        Storyboard.SetTargetProperty(anim, "Opacity");
        sb.Children.Add(anim);
        sb.Begin();
    }

    private void UpdateStatusPillTitle(string? connectionState = null)
    {
        if (string.Equals(currentRoute, "media", StringComparison.OrdinalIgnoreCase))
        {
            StatusPillText.Text = string.IsNullOrWhiteSpace(connectionState) ? "BackThread" : connectionState;
        }
        else if (routes.TryGetValue(currentRoute, out var entry))
        {
            StatusPillText.Text = entry.Title;
        }
    }

    private async Task RefreshStatusPillAsync()
    {
        try
        {
            var st = await daemon.CallAsync(DaemonOperations.StatusGet);
            string state = st.Str("state", "disconnected");
            string route = st.Str("activeRoute", "None");
            bool connected = string.Equals(state, "connected", StringComparison.OrdinalIgnoreCase);
            StatusDot.Fill = new SolidColorBrush(connected
                ? Color.FromArgb(255, 54, 211, 153)
                : Color.FromArgb(255, 245, 158, 11));
            string summary = connected ? $"Connected · {route}" : "Waiting for iPhone";
            UpdateStatusPillTitle(summary);
        }
        catch
        {
            StatusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 239, 68, 68));
            UpdateStatusPillTitle("Daemon offline");
        }
    }

    private void OnHamburgerClick(object sender, RoutedEventArgs e) => SetDrawerOpen(!drawerOpen);
    private void OnCloseDrawerClick(object sender, RoutedEventArgs e) => SetDrawerOpen(false);
    private void OnBackdropPressed(object sender, PointerRoutedEventArgs e) => SetDrawerOpen(false);

    private void OnDrawerNavClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string route })
        {
            SetDrawerOpen(false);
            NavigateTo(route);
        }
    }

    private void SetDrawerOpen(bool open)
    {
        drawerOpen = open;
        if (open)
        {
            DrawerOverlay.Visibility = Visibility.Visible;
            TopLeftChrome.Opacity = 1.0;
        }

        var slide = new DoubleAnimation
        {
            To = open ? 0 : -290,
            Duration = new Duration(TimeSpan.FromMilliseconds(open ? 230 : 180)),
            EasingFunction = new CubicEase { EasingMode = open ? EasingMode.EaseOut : EasingMode.EaseIn }
        };
        var fade = new DoubleAnimation
        {
            To = open ? 1.0 : 0.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(open ? 200 : 160))
        };

        var sb = new Storyboard();
        Storyboard.SetTarget(slide, DrawerTranslate);
        Storyboard.SetTargetProperty(slide, "X");
        Storyboard.SetTarget(fade, DrawerBackdrop);
        Storyboard.SetTargetProperty(fade, "Opacity");
        sb.Children.Add(slide);
        sb.Children.Add(fade);
        sb.Completed += (_, _) =>
        {
            if (!drawerOpen)
                DrawerOverlay.Visibility = Visibility.Collapsed;
        };
        sb.Begin();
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
