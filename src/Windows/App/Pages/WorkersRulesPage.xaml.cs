using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BackThread.App.Pages;

public sealed partial class WorkersRulesPage : Page
{
    private readonly DaemonClient daemon;
    private bool updatingProfile;

    public WorkersRulesPage(DaemonClient daemon)
    {
        this.daemon = daemon;
        InitializeComponent();
        Loaded += async (_, _) => await RefreshAsync();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void OnPowerProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingProfile)
            return;
        if (PowerProfileCombo.SelectedItem is not ComboBoxItem { Tag: string profile })
            return;

        try
        {
            await daemon.CallAsync(DaemonOperations.PowerProfileSet, new PowerProfileRequest(profile));
            ShowStatus(InfoBarSeverity.Success, "Power profile updated", $"Active profile: {profile}");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Failed to update power profile", ex.Message);
        }
    }

    private async void OnEvaluateClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string kind = (JobKindBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "ocr.extract";
            double mb = double.TryParse(PayloadMbBox.Text, out double v) ? Math.Max(0.1, v) : 4.0;
            var res = await daemon.CallAsync(DaemonOperations.OffloadEvaluate, new OffloadRequest(kind, (long)(mb * 1024 * 1024)));
            EvalResultText.Text = $"Target: {res.Str("target")} · Offload: {res.Str("shouldOffload")} · {res.Str("reason")} (PC {res.Str("estimatedPcMs")} ms vs iPhone {res.Str("estimatedPhoneTotalMs")} ms)";
        }
        catch (Exception ex)
        {
            EvalResultText.Text = "Evaluate failed: " + ex.Message;
        }
    }

    private async void OnPauseRulesClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await daemon.CallAsync(DaemonOperations.RulesPause, new RulesPauseRequest(60));
            ShowStatus(InfoBarSeverity.Informational, "Rules paused", "Automation rules paused for 60 minutes.");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Failed to pause rules", ex.Message);
        }
    }

    private async void OnResumeRulesClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await daemon.CallAsync(DaemonOperations.RulesPause, new RulesPauseRequest(0));
            ShowStatus(InfoBarSeverity.Success, "Rules resumed", "Automation rules are active.");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Failed to resume rules", ex.Message);
        }
    }

    private async Task RefreshAsync()
    {
        try
        {
            var offload = await daemon.CallAsync(DaemonOperations.OffloadStatus);
            SelectProfile(offload.Str("powerProfile", "Balanced"));
            string eligibility = offload.Bool("phoneEligibleForCompute") ? "Eligible" : "Guarded";
            string autoPip = offload.Bool("autoPipRecommended") ? "Recommended" : "Idle";
            OffloadSummaryText.Text = $"{eligibility} ({offload.Str("deviceTier")}) · {offload.Str("phoneHealthReason")} · Auto-PiP: {autoPip} · Offloaded: {offload.Str("offloadedJobsCount", "0")}";

            var rules = await daemon.CallAsync(DaemonOperations.RulesStatus);
            int activeCount = rules.Items("active").Count();
            RulesSummaryText.Text = $"{activeCount} active · Configured: {rules.Str("configured", "0")}";

            var cg = await daemon.CallAsync(DaemonOperations.ChargeGuardStatus);
            string cgState = cg.Bool("enabled") ? cg.Str("lastPowerState", "Monitoring") : "Disabled";
            ChargeGuardText.Text = $"State: {cgState} · Target range: {cg.Str("minPercent", "50")}%–{cg.Str("maxPercent", "80")}% (configured in local.json)";

            var gpu = await daemon.CallAsync(DaemonOperations.GpuSample);
            var firstGpu = gpu.Items("gpus").FirstOrDefault();
            GpuSummaryText.Text = firstGpu.ValueKind == System.Text.Json.JsonValueKind.Object
                ? $"GPU: {firstGpu.Str("name", "GPU")} · Utilization: {(firstGpu.Num("utilizationPercent") is double u ? $"{u:0}%" : "n/a")}"
                : "GPU: No telemetry reported";

            var dev = await daemon.CallAsync(DaemonOperations.DevSample);
            int models = dev.Items("loadedOllamaModels").Count();
            int procs = dev.Items("activeDevProcesses").Count();
            string devState = dev.Bool("enabled") ? (dev.Bool("ollamaReachable") ? $"Ollama reachable ({models} models)" : "Enabled") : "Opt-in off";
            DevSummaryText.Text = $"Dev monitor: {devState} · Active dev processes: {procs}";
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Unable to refresh worker status", ex.Message);
        }
    }

    private void SelectProfile(string profile)
    {
        updatingProfile = true;
        try
        {
            foreach (object item in PowerProfileCombo.Items)
            {
                if (item is ComboBoxItem cbi &&
                    cbi.Tag is string tag &&
                    string.Equals(tag, profile, StringComparison.OrdinalIgnoreCase))
                {
                    PowerProfileCombo.SelectedItem = cbi;
                    return;
                }
            }
        }
        finally
        {
            updatingProfile = false;
        }
    }

    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Title = title;
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;
    }
}
