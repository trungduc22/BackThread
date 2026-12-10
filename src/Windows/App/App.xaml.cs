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
        this.UnhandledException += (_, e) => LogStartupCrash("UnhandledException", e.Exception);
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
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
        catch (Exception ex)
        {
            LogStartupCrash("OnLaunched", ex);
            throw;
        }
    }

    private static void LogStartupCrash(string source, Exception? ex)
    {
        if (ex is null) return;
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BackThread");
            Directory.CreateDirectory(dir);
            File.AppendAllText(
                Path.Combine(dir, "app-crash.log"),
                $"[{DateTimeOffset.Now:O}] {source}: {ex}\r\n");
        }
        catch { }
    }
}
