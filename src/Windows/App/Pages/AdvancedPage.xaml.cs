using System.Diagnostics;
using System.Reflection;
using System.Text;
using BackThread.App.Services;
using BackThread.Desktop;
using BackThread.Ssh;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NativeShellKit.Abstractions.Navigation;
using NativeShellKit.Abstractions.Settings;
using NativeShellKit.Updating;
using NativeShellKit.Windows.Startup;
using NativeShellKit.WinUI.Shell;
using Windows.ApplicationModel.DataTransfer;

namespace BackThread.App.Pages;

public sealed partial class AdvancedPage : Page
{
    private readonly DaemonClient daemon;
    private readonly LocalizationService loc;
    private readonly WindowsStartupService startup;
    private readonly IDiagnosticsService diagnostics;
    private readonly ShellWindowService? windowService;
    private readonly UpdateManager updater;
    private readonly Func<AppThemeMode> getTheme;
    private readonly Action<AppThemeMode> setTheme;
    private readonly Action closeApp;
    private bool initializing;

    public AdvancedPage(
        DaemonClient daemon,
        LocalizationService loc,
        WindowsStartupService startup,
        IDiagnosticsService diagnostics,
        ShellWindowService? windowService,
        UpdateManager updater,
        Func<AppThemeMode> getTheme,
        Action<AppThemeMode> setTheme,
        Action closeApp)
    {
        this.daemon = daemon;
        this.loc = loc;
        this.startup = startup;
        this.diagnostics = diagnostics;
        this.windowService = windowService;
        this.updater = updater;
        this.getTheme = getTheme;
        this.setTheme = setTheme;
        this.closeApp = closeApp;
        InitializeComponent();

        UpdatesCard.Attach(updater);
        UpdatesCard.OnBeforeInstallExitAsync = async ct =>
        {
            try { await daemon.CallAsync(DaemonOperations.DaemonShutdown, ct: ct); } catch { }
            DispatcherQueue.TryEnqueue(() => closeApp());
            await Task.Delay(250, ct);
        };

        initializing = true;
        StartupToggle.IsOn = startup.IsEnabled();
        SelectTheme(getTheme());
        SelectLanguage(loc.Preference);
        ApplyLocalization();
        initializing = false;

        string? infoVer = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        VersionText.Text = $"Version {infoVer ?? "0.3.0-preview.11"} · MIT License";
        InstallDiagBox.Text = BuildRuntimeDiagnosticReport();

        Loaded += async (_, _) => await RefreshAsync();
    }

    private void ApplyLocalization()
    {
        LanguageTitleText.Text = loc.T("advanced.language.title");
        LanguageDescText.Text = loc.T("advanced.language.desc");
        LangSystemItem.Content = loc.T("advanced.language.system");
        CopyDiagButton.Content = loc.T("advanced.diagnostics.copy");
    }

    private void SelectLanguage(AppLanguagePreference pref)
    {
        string target = pref.ToString();
        foreach (object item in LanguageCombo.Items)
        {
            if (item is ComboBoxItem cbi &&
                cbi.Tag is string tag &&
                string.Equals(tag, target, StringComparison.OrdinalIgnoreCase))
            {
                LanguageCombo.SelectedItem = cbi;
                return;
            }
        }
    }

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (initializing || LanguageCombo.SelectedItem is not ComboBoxItem { Tag: string tag })
            return;
        var pref = tag switch
        {
            "Vietnamese" => AppLanguagePreference.Vietnamese,
            "English" => AppLanguagePreference.English,
            _ => AppLanguagePreference.System
        };
        loc.SetPreference(pref);
    }

    private void OnCopyDiagnosticsClick(object sender, RoutedEventArgs e)
    {
        string report = BuildRuntimeDiagnosticReport();
        InstallDiagBox.Text = report;
        var pkg = new DataPackage();
        pkg.SetText(report);
        Clipboard.SetContent(pkg);
        ShowStatus(InfoBarSeverity.Success, loc.T("advanced.diagnostics.title"), loc.T("advanced.diagnostics.copied"));
    }

    private string BuildRuntimeDiagnosticReport()
    {
        var appAsm = Assembly.GetExecutingAssembly();
        string infoVer = appAsm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        int plusIdx = infoVer.IndexOf('+');
        string appVersion = plusIdx > 0 ? infoVer[..plusIdx] : infoVer;
        string sourceCommit = plusIdx > 0 ? infoVer[(plusIdx + 1)..] : "local";

        string exePath = Environment.ProcessPath ?? AppContext.BaseDirectory;
        var nskAsm = typeof(ShellWindowService).Assembly;
        string nskVer = nskAsm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? nskAsm.GetName().Version?.ToString() ?? "unknown";
        string nskPath = nskAsm.Location;

        string winAppSdkVer = typeof(Microsoft.UI.Xaml.Window).Assembly.GetName().Version?.ToString() ?? "unknown";
        var winDiag = windowService?.CaptureWindowDiagnostics();
        bool isInstalled = File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

        var sb = new StringBuilder();
        sb.AppendLine($"Application Version : {appVersion}");
        sb.AppendLine($"Source Commit       : {sourceCommit}");
        sb.AppendLine($"Executable Path     : {exePath}");
        sb.AppendLine($"Process ID          : {Environment.ProcessId}");
        sb.AppendLine($"NativeShellKit      : {nskVer}");
        sb.AppendLine($"NativeShellKit Path : {nskPath}");
        sb.AppendLine($"Windows Version     : {Environment.OSVersion.VersionString}");
        sb.AppendLine($"Windows App SDK     : {winAppSdkVer}");
        sb.AppendLine($"Title-Bar Mode      : {(winDiag is null ? "unknown" : $"{winDiag.RequestedTitleBarMode} (Integrated={winDiag.IsIntegratedTitleBarActive}, Extends={winDiag.ExtendsContentIntoTitleBar}, NativeMinMax={winDiag.UsesNativePresenterMinMax}, Subclass={winDiag.UsesWin32Subclass})")}");
        sb.AppendLine($"Rendering Scale     : {(winDiag?.RasterizationScale ?? 1.0):0.00}x");
        sb.AppendLine($"Installation Type   : {(isInstalled ? "Installed (Inno Setup)" : "Portable / Dev")}");
        sb.AppendLine($"UI Language         : {loc.Preference} (effective={loc.EffectiveLanguageCode})");
        return sb.ToString().TrimEnd();
    }

    private void OnStartupToggled(object sender, RoutedEventArgs e)
    {
        if (initializing)
            return;

        if (StartupToggle.IsOn)
        {
            string? daemonExe = DaemonContract.ResolveSibling(DaemonContract.DaemonExecutableName, DaemonContract.DaemonPathEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(daemonExe))
            {
                startup.Enable(daemonExe, startMinimized: true);
                ShowStatus(InfoBarSeverity.Success, "Auto-start enabled", "BackThread.Daemon will start automatically at sign-in.");
            }
            else
            {
                initializing = true;
                StartupToggle.IsOn = false;
                initializing = false;
                ShowStatus(InfoBarSeverity.Warning, "Daemon executable not found", "BackThread.Daemon.exe was not found next to BackThread.App.exe.");
            }
        }
        else
        {
            startup.Disable();
            ShowStatus(InfoBarSeverity.Informational, "Auto-start disabled", "BackThread.Daemon will not launch automatically at sign-in.");
        }
    }

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (initializing)
            return;
        if (ThemeCombo.SelectedItem is not ComboBoxItem { Tag: string tag })
            return;

        var mode = tag switch
        {
            "Light" => AppThemeMode.Light,
            "Dark" => AppThemeMode.Dark,
            _ => AppThemeMode.System
        };
        setTheme(mode);
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void OnShutdownDaemonClick(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "Stop BackThread daemon?",
            Content = "Stopping the daemon will end active USB/Wi-Fi streaming and close BackThread Settings.",
            PrimaryButtonText = "Stop daemon",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        try
        {
            await daemon.CallAsync(DaemonOperations.DaemonShutdown);
            closeApp();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Shutdown failed", ex.Message);
        }
    }

    private async Task RefreshAsync()
    {
        var uiMetrics = diagnostics.CaptureMetrics();
        UiMetricsText.Text = $"Settings UI: {uiMetrics.WorkingSetBytes / (1024.0 * 1024.0):0.0} MB working set · {uiMetrics.ThreadCount} threads (exits when closed)";

        try
        {
            var d = await daemon.CallAsync(DaemonOperations.DiagnosticsSnapshot);
            double wsMb = (d.Num("workingSetBytes") ?? 0) / (1024.0 * 1024.0);
            DaemonMetricsText.Text = $"Daemon: {wsMb:0.0} MB · PID {d.Str("processId")} · {d.Str("threadCount")} threads · Uptime {d.Str("uptimeSeconds")}s";
            PipeMetricsText.Text = $"IPC pipe: {d.Str("pipeName")} ({d.Str("allowedOperations")} allowlisted operations)";

            var logs = await daemon.CallAsync(DaemonOperations.LogsTail, new { count = 80 });
            LogsBox.Text = string.Join(Environment.NewLine, logs.Items("lines").Select(l => l.GetString()));
        }
        catch (Exception ex)
        {
            DaemonMetricsText.Text = "Daemon: offline or unreachable";
            ShowStatus(InfoBarSeverity.Warning, "Daemon diagnostics unavailable", ex.Message);
        }
    }

    private void SelectTheme(AppThemeMode mode)
    {
        string target = mode switch
        {
            AppThemeMode.Light => "Light",
            AppThemeMode.Dark => "Dark",
            _ => "System"
        };
        foreach (object item in ThemeCombo.Items)
        {
            if (item is ComboBoxItem cbi &&
                cbi.Tag is string tag &&
                string.Equals(tag, target, StringComparison.OrdinalIgnoreCase))
            {
                ThemeCombo.SelectedItem = cbi;
                return;
            }
        }
    }

    private void OnSshAuthMethodChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SshPasswordPanel is null)
            return;
        bool isPassword = SshAuthMethodCombo.SelectedItem is ComboBoxItem { Tag: string tag } &&
            string.Equals(tag, "Password", StringComparison.OrdinalIgnoreCase);
        SshPasswordPanel.Visibility = isPassword ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSaveSshPasswordClick(object sender, RoutedEventArgs e)
    {
        string deviceId = (SshDeviceIdBox.Text ?? string.Empty).Trim();
        string username = string.IsNullOrWhiteSpace(SshUsernameBox.Text) ? "root" : SshUsernameBox.Text.Trim();
        string password = SshPasswordBox.Password ?? string.Empty;

        if (string.IsNullOrWhiteSpace(deviceId))
        {
            ShowStatus(InfoBarSeverity.Warning, "Device ID required", "Enter the authorized iPhone Device ID before saving an SSH credential.");
            return;
        }
        if (string.IsNullOrEmpty(password))
        {
            ShowStatus(InfoBarSeverity.Warning, "Password required", "Enter your SSH password explicitly; BackThread never supplies a default password.");
            return;
        }
        if (SshRememberPasswordCheck.IsChecked != true)
        {
            ShowStatus(InfoBarSeverity.Informational, "Remember password unchecked", "Check 'Remember password in Windows Credential Manager' to persist this credential securely.");
            return;
        }

        var store = new WindowsCredentialManagerSshStore();
        bool saved = store.SavePassword(deviceId, username, password);
        SshPasswordBox.Password = string.Empty;
        if (saved)
            ShowStatus(InfoBarSeverity.Success, "SSH credential saved", $"Stored protected SSH password for {username}@{deviceId} in Windows Credential Manager.");
        else
            ShowStatus(InfoBarSeverity.Error, "Credential store error", "Could not store the SSH credential in Windows Credential Manager.");
    }

    private void OnForgetSshPasswordClick(object sender, RoutedEventArgs e)
    {
        string deviceId = (SshDeviceIdBox.Text ?? string.Empty).Trim();
        string username = string.IsNullOrWhiteSpace(SshUsernameBox.Text) ? "root" : SshUsernameBox.Text.Trim();
        SshPasswordBox.Password = string.Empty;
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            ShowStatus(InfoBarSeverity.Warning, "Device ID required", "Enter the Device ID whose saved SSH password you want to remove.");
            return;
        }

        var store = new WindowsCredentialManagerSshStore();
        bool removed = store.DeletePassword(deviceId, username);
        ShowStatus(InfoBarSeverity.Informational,
            removed ? "Saved SSH password removed" : "No saved SSH password found",
            removed
                ? $"Removed saved SSH credential for {username}@{deviceId} from Windows Credential Manager."
                : $"No saved SSH credential existed for {username}@{deviceId}.");
    }

    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Title = title;
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;
    }
}
