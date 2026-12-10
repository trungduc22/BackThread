using BackThread.App.Pages;
using BackThread.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using BackThread.Desktop;
using NativeShellKit.Abstractions.Identity;
using NativeShellKit.Core.Modules;
using NativeShellKit.DesignSystem.Controls;
using NativeShellKit.DesignSystem.Pages;
using NativeShellKit.Diagnostics.Logging;
using SdkText = NativeShellKit.Localization.LocalizationService;
using Microsoft.UI.Xaml.Media.Imaging;
using NativeShellKit.Abstractions.DependencyInjection;
using NativeShellKit.Abstractions.Lifecycle;
using NativeShellKit.Abstractions.Navigation;
using NativeShellKit.Abstractions.Notifications;
using NativeShellKit.Abstractions.Settings;
using NativeShellKit.Updating;
using NativeShellKit.Windows.SingleInstance;
using NativeShellKit.Windows.Startup;
using NativeShellKit.WinUI.Shell;
using NativeShellKit.WinUI.Theming;

namespace BackThread.App;

public sealed partial class MainWindow : Window
{
    private readonly INavigationService navigation;
    private readonly IThemeService theme;
    private readonly INotificationService notifications;
    private readonly IShellWindowService windowService;
    private readonly DaemonClient daemon;
    private readonly LocalizationService localization;
    private readonly WindowsStartupService startup;
    private readonly IDiagnosticsService diagnostics;
    private readonly SingleInstanceCoordinator coordinator;
    private readonly UpdateManager updater;
    private readonly IDisposable shellAttachment;
    private readonly ISettingsStore<AppearancePreferences> appearance;
    private readonly ISettingsStore<UpdateStartupSettings> updateSettings;
    private readonly SdkText sdkText;
    private readonly SpotlightEffects effects = new();
    private readonly ModuleRuntimeCoordinator modules = new();
    private readonly RedactingFileLogger logger;

    private readonly Dictionary<string, string> routeAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["offload"] = "workers",
        ["streamdeck"] = "deck",
        ["rules"] = "workers",
        ["kvm"] = "mesh",
        ["filedrag"] = "mesh"
    };

    public MainWindow(IAppHost host, ISettingsStore<AppearancePreferences> appearance,
        ISettingsStore<UpdateStartupSettings> updateSettings, string? initialPage = null)
    {
        InitializeComponent();

        navigation = host.Services.GetRequiredService<INavigationService>();
        theme = host.Services.GetRequiredService<IThemeService>();
        notifications = host.Services.GetRequiredService<INotificationService>();
        windowService = host.Services.GetRequiredService<IShellWindowService>();
        daemon = host.Services.GetRequiredService<DaemonClient>();
        localization = host.Services.GetRequiredService<LocalizationService>();
        startup = host.Services.GetRequiredService<WindowsStartupService>();
        diagnostics = host.Services.GetRequiredService<IDiagnosticsService>();
        coordinator = host.Services.GetRequiredService<SingleInstanceCoordinator>();
        updater = host.Services.GetRequiredService<UpdateManager>();

        this.appearance = appearance;
        this.updateSettings = updateSettings;
        sdkText = new SdkText(localization.EffectiveLanguageCode);
        logger = new RedactingFileLogger(host.Services.GetRequiredService<AppIdentity>());
        logger.Log(SdkLogLevel.Info, "Dashboard", "BackThread dashboard opened.");
        effects.Enabled = appearance.Current.VisualEffects;
        ShellFrame.NavigationAnimationsEnabled = effects.Enabled;
        effects.Changed += (_, _) => ShellFrame.NavigationAnimationsEnabled = effects.Enabled;
        updater.Options.Channel = updateSettings.Current.Channel;
        updater.Options.AutoCheckOnStartup = updateSettings.Current.AutoCheckOnStartup;
        sdkText.LanguageChanged += OnSdkLanguageChanged;
        RegisterRoutes();

        var searchBox = new AutoSuggestBox
        {
            PlaceholderText = localization.IsVietnamese ? "Tìm thiết bị, âm thanh, cài đặt... (Ctrl+K)" : "Search devices, audio, settings... (Ctrl+K)",
            QueryIcon = new SymbolIcon(Symbol.Find),
            Width = 340,
            VerticalAlignment = VerticalAlignment.Center
        };
        searchBox.QuerySubmitted += (_, args) => HandleSearchQuery(args.QueryText);
        ShellFrame.TitleBarSearchContent = searchBox;

        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "backthread.ico");
        if (File.Exists(iconPath))
        {
            try { ShellFrame.AppIconSource = new BitmapImage(new Uri(iconPath)); } catch { }
        }

        shellAttachment = ShellFrame.AttachServices(
            navigation,
            theme,
            notifications,
            windowService,
            window: this,
            appTitle: localization.T("app.title"));
        if (theme is WinUiThemeService wts)
        {
            wts.ApplyTheme(appearance.Current.Theme, AccentSourceMode.System, null, ShellBackdropKind.MicaAlt);
            wts.TryApplyBackdrop(this, ShellBackdropKind.MicaAlt);
        }
        else
        {
            theme.ApplyTheme(appearance.Current.Theme);
        }

        if (windowService is ShellWindowService sws)
        {
            if (File.Exists(iconPath))
                sws.TrySetWindowIcon(iconPath);

            sws.SetSizeConstraints(
                new WindowSizeConstraints(
                    MinWidthDip: 800,
                    MinHeightDip: 560,
                    RecommendedWidthDip: 1060,
                    RecommendedHeightDip: 720),
                resizeToRecommended: true);
        }

        localization.LanguageChanged += OnLanguageChanged;
        coordinator.ActivationCommandReceived += OnActivationCommand;
        Closed += async (_, _) =>
        {
            localization.LanguageChanged -= OnLanguageChanged;
            coordinator.ActivationCommandReceived -= OnActivationCommand;
            sdkText.LanguageChanged -= OnSdkLanguageChanged;
            shellAttachment.Dispose();
            if (windowService is IDisposable disposableWindowService)
                disposableWindowService.Dispose();
            await modules.DisposeAsync();
        };

        NavigateTo(initialPage ?? "overview");
        _ = CheckForUpdatesOnStartupAsync();
    }

    private async void SetThemeMode(AppThemeMode mode)
    {
        if (theme is WinUiThemeService wts)
            wts.ApplyTheme(mode, AccentSourceMode.System, null, ShellBackdropKind.MicaAlt);
        else
            theme.ApplyTheme(mode);
        try
        {
            var prefs = appearance.Current;
            prefs.Theme = mode;
            await appearance.SaveAsync(prefs);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.Log(SdkLogLevel.Warning, "Appearance", "Theme preference could not be saved.");
        }
    }

    private void OnSdkLanguageChanged(object? sender, EventArgs e)
    {
        if (sdkText.Language != (localization.IsVietnamese ? SdkText.Vietnamese : SdkText.English))
            localization.SetPreference(sdkText.Language == SdkText.Vietnamese
                ? AppLanguagePreference.Vietnamese : AppLanguagePreference.English);
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            sdkText.Language = localization.EffectiveLanguageCode;
            string currentRoute = navigation.CurrentRoute ?? "overview";
            RegisterRoutes();
            ShellFrame.AppTitle = localization.T("app.title");
            Title = localization.T("app.title");
            ShellFrame.ClearViewCache();
            ShellFrame.RebuildNavigationItems();
            NavigateTo(currentRoute);
        });
    }

    private void RegisterRoutes()
    {
        Add("overview", localization.T("nav.overview"), "home",
            () => new OverviewPage(daemon, NavigateTo, this, effects, localization), 0);
        Add("devices", localization.T("nav.devices"), "phone_laptop", () => new DevicesPairingPage(daemon, localization), 1);
        Add("mesh", localization.T("nav.mesh"), "grid", () => new MeshKvmPage(daemon, localization), 2);
        Add("companion", localization.IsVietnamese ? "Màn hình phụ" : "Companion", "developer_board", () => new CompanionSurfacePage(daemon, localization), 3);
        Add("modules", "Module", "apps", () => new ModulesPage(daemon, NavigateTo, localization), 4);

        // Secondary & specialized routes live inside Home Quick Controls, Module cards, Settings, or Ctrl+K search.
        Add("audio", localization.T("nav.audio"), "speaker_2", () => new AudioPage(daemon, localization), 10, hidden: true);
        Add("deck", localization.T("nav.deck"), "grid", () => new StreamDeckPage(daemon, localization), 11, hidden: true);
        Add("connection", localization.T("nav.connection"), "wifi_1", () => new ConnectionPage(daemon, NavigateTo, localization), 12, hidden: true);
        Add("media", localization.T("nav.media"), "play", () => new MediaPipPage(daemon), 13, hidden: true);
        Add("notifications", localization.T("nav.notifications"), "alert", () => new NotificationsIntegrationsPage(daemon, notifications, localization, NavigateTo), 14, hidden: true);
        Add("workers", localization.T("nav.workers"), "bot", () => new WorkersRulesPage(daemon), 15, hidden: true);
        Add("settings", sdkText["Settings"], "settings", CreateSettings, 9, footer: true);
        Add("diagnostics", sdkText["Diagnostics"], "stethoscope", () => new DiagnosticsPage(sdkText, logger),
            16, hidden: true);
        Add("about", sdkText["About"], "info", CreateAbout, 17, hidden: true);
        Add("updates", sdkText["App update"], "arrow_sync", CreateUpdates, 18, hidden: true);
        Add("advanced", localization.T("nav.advanced"), "wrench",
            () => new AdvancedPage(daemon, localization, startup, diagnostics, windowService as ShellWindowService,
                () => theme.CurrentMode, SetThemeMode, Close), 19, hidden: true);

        void Add(string id, string label, string icon, Func<object> factory, int order, bool footer = false, bool hidden = false) =>
            navigation.RegisterRoute(new NavigationRouteDescriptor(id, label, "", factory, Order: order,
                IsFooterItem: footer, CachePolicy: NavigationCachePolicy.Transient)
            { FluentIcon = icon, ShowInNavigation = !hidden });
    }

    private void HandleSearchQuery(string? rawQuery)
    {
        string q = (rawQuery ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(q))
            return;

        if (q.Contains("mesh") || q.Contains("kvm") || q.Contains("drag") || q.Contains("kéo") || q.Contains("chuột") || q.Contains("màn hình")) NavigateTo("mesh");
        else if (q.Contains("companion") || q.Contains("minecraft") || q.Contains("portal") || q.Contains("camera") || q.Contains("surface")) NavigateTo("companion");
        else if (q.Contains("module") || q.Contains("mô")) NavigateTo("modules");
        else if (q.Contains("audio") || q.Contains("âm") || q.Contains("trễ") || q.Contains("sync")) NavigateTo("audio");
        else if (q.Contains("dev") || q.Contains("thiết bị") || q.Contains("qr") || q.Contains("iphone")) NavigateTo("devices");
        else if (q.Contains("deck") || q.Contains("phím")) NavigateTo("deck");
        else if (q.Contains("notif") || q.Contains("thông báo") || q.Contains("omni")) NavigateTo("notifications");
        else if (q.Contains("work") || q.Contains("tác vụ")) NavigateTo("workers");
        else if (q.Contains("diag") || q.Contains("chẩn")) NavigateTo("diagnostics");
        else if (q.Contains("adv") || q.Contains("nâng cao") || q.Contains("ssh")) NavigateTo("advanced");
        else if (q.Contains("set") || q.Contains("cài đặt")) NavigateTo("settings");
        else NavigateTo("overview");
    }

    private StandardSettingsPage CreateSettings()
    {
        var page = new StandardSettingsPage(sdkText, appearance, updateSettings, theme, effects,
            () => NavigateTo("diagnostics"), () => NavigateTo("about"), updater,
            AppSettingsCapabilities.Autostart | AppSettingsCapabilities.Modules, capability =>
                capability == AppSettingsCapabilities.Modules ? RouteButton("Module", "modules") : CreateAutostartToggle());

        if (page.Content is ScrollViewer { Content: StackPanel body })
        {
            body.Padding = new Thickness(16, 0, 16, 16);
            body.Children.OfType<UpdateSettingsCard>().Single().OnBeforeInstallExitAsync = StopForUpdateAsync;
            body.Children.Add(new SettingsRow
            {
                Header = localization.T("nav.notifications"),
                Description = localization.T("settings.notifications_desc"),
                Icon = NskIcon.Create("alert"),
                ActionContent = RouteButton(localization.T("nav.notifications"), "notifications")
            });
            body.Children.Add(new SettingsRow
            {
                Header = localization.T("nav.workers"),
                Description = localization.T("settings.workers_desc"),
                Icon = NskIcon.Create("bot"),
                ActionContent = RouteButton(localization.T("nav.workers"), "workers")
            });
            body.Children.Add(new SettingsRow
            {
                Header = localization.T("nav.advanced"),
                Description = localization.T("settings.advanced_desc"),
                Icon = NskIcon.Create("wrench"),
                ActionContent = RouteButton(localization.T("nav.advanced"), "advanced")
            });
        }
        return page;
    }

    private ToggleSwitch CreateAutostartToggle()
    {
        var toggle = new ToggleSwitch { IsOn = startup.IsEnabled(), OnContent = null, OffContent = null, MinWidth = 0 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, sdkText["Autostart"]);
        toggle.Toggled += (_, _) =>
        {
            if (toggle.IsOn == startup.IsEnabled())
                return;
            try
            {
                if (toggle.IsOn)
                {
                    string? path = DaemonContract.ResolveSibling(DaemonContract.DaemonExecutableName, DaemonContract.DaemonPathEnvironmentVariable);
                    if (path is null)
                        throw new FileNotFoundException("BackThread.Daemon.exe is required for autostart.");
                    startup.Enable(path, startMinimized: true);
                }
                else
                    startup.Disable();
            }
            catch (Exception ex)
            {
                toggle.IsOn = startup.IsEnabled();
                logger.Log(SdkLogLevel.Warning, "Autostart", ex.Message);
            }
        };
        return toggle;
    }

    private ModuleManagerPage CreateModules()
    {
        var page = new ModuleManagerPage(modules, sdkText, []);
        if (page.Content is ScrollViewer { Content: StackPanel body })
            body.Children.Add(new TextBlock
            {
                Text = localization.IsVietnamese ? "Hiện chưa có mô-đun tùy chọn cho BackThread." : "No optional modules are currently available for BackThread.",
                TextWrapping = TextWrapping.Wrap
            });
        return page;
    }

    private AboutPage CreateAbout()
    {
        var assembly = typeof(MainWindow).Assembly;
        var version = System.Reflection.CustomAttributeExtensions
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(assembly)?.InformationalVersion;
        string[] parts = (version ?? DaemonContract.Version).Split('+', 2);
        return new AboutPage(sdkText, new("BackThread", parts[0],
            typeof(NskIcon).Assembly.GetName().Version?.ToString(3) ?? "—",
            assembly.GetName().Version?.ToString() ?? "—", parts.Length == 2 ? parts[1] : "—",
            updater.Options.Channel.ToString(), "MIT", new Uri("https://github.com/trungduc22/BackThread"),
            LopitanCoreVersion: "0.6.0-alpha.1", ModuleSummary: modules.ListModules().Count.ToString()));
    }

    private ScrollViewer CreateUpdates()
    {
        var card = new UpdateSettingsCard(sdkText) { OnBeforeInstallExitAsync = StopForUpdateAsync };
        card.Attach(updater);
        card.ChannelChanged += async (_, channel) =>
        {
            try
            {
                var prefs = updateSettings.Current;
                prefs.Channel = channel;
                await updateSettings.SaveAsync(prefs);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.Log(SdkLogLevel.Warning, "Updates", "Update channel could not be saved.");
            }
        };
        return new ScrollViewer { Content = card, Padding = new Thickness(16) };
    }

    private Button RouteButton(string label, string route)
    {
        var button = new Button { Content = label };
        button.Click += (_, _) => NavigateTo(route);
        return button;
    }

    private async Task StopForUpdateAsync(CancellationToken ct)
    {
        try { await daemon.CallAsync(DaemonOperations.DaemonShutdown, ct); }
        catch (DaemonException ex) { logger.Log(SdkLogLevel.Warning, "Updates", ex.Message); }
        await Task.Delay(250, ct);
        DispatcherQueue.TryEnqueue(Close);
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
            var result = await updater.CheckOnStartupAsync(updateSettings).ConfigureAwait(false);
            if (result is { IsUpdateAvailable: true, LatestRelease: not null })
            {
                await notifications.PublishAsync(new AppNotificationRequest(
                    "Update available",
                    $"BackThread v{result.LatestRelease.Version} is available. Open Settings to download and install.",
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
