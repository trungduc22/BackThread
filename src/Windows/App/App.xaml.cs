using Microsoft.UI.Xaml;
using NativeShellKit.Abstractions.Lifecycle;
using NativeShellKit.Abstractions.DependencyInjection;
using NativeShellKit.Abstractions.Settings;
using NativeShellKit.DesignSystem.Pages;
using NativeShellKit.Updating;
using NativeShellKit.DesignSystem.Themes;

namespace BackThread.App;

public sealed partial class App : Application
{
    private readonly IAppHost host;
    private readonly string? initialPage;
    private MainWindow? window;

    public App(IAppHost host, string? initialPage = null)
    {
        this.host = host;
        this.initialPage = initialPage;
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        DesignSystemThemeResources.EnsureLoaded();
        await host.StartAsync();
        var settings = host.Services.GetRequiredService<ISettingsService>();
        var appearance = AppearancePreferences.GetStore(settings);
        var updates = UpdateStartupSettings.GetStore(settings);
        await appearance.LoadAsync();
        await updates.LoadAsync();
        window = new MainWindow(host, appearance, updates, initialPage);
        window.Activate();
    }
}
