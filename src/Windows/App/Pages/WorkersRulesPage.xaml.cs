using System.Text.Json;
using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BackThread.App.Pages;

public sealed partial class WorkersRulesPage : Page
{
    private readonly DaemonClient daemon;
    private bool updatingProfile;
    private string? editingJobId;
    private string? editingTemplateId;
    private JsonElement[] cachedTemplates = [];

    public WorkersRulesPage(DaemonClient daemon)
    {
        this.daemon = daemon;
        InitializeComponent();
        Loaded += async (_, _) => await RefreshAsync();
    }

    private void OnWorkersSectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        string tag = (sender.SelectedItem as SelectorBarItem)?.Tag as string ?? "cron_jobs";
        CronJobsSectionPanel.Visibility = tag == "cron_jobs" ? Visibility.Visible : Visibility.Collapsed;
        CronTemplatesSectionPanel.Visibility = tag == "cron_templates" ? Visibility.Visible : Visibility.Collapsed;
        CronLogsSectionPanel.Visibility = tag == "cron_logs" ? Visibility.Visible : Visibility.Collapsed;
        PcWorkersSectionPanel.Visibility = tag == "pc_workers" ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void OnTemplateSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CronTemplateCombo.SelectedItem is ComboBoxItem { Tag: string tid })
        {
            var found = cachedTemplates.FirstOrDefault(t => string.Equals(t.Str("id"), tid, StringComparison.OrdinalIgnoreCase));
            if (found.ValueKind == JsonValueKind.Object)
            {
                CronTemplateDescText.Text = found.Str("description", "");
            }
        }
    }

    private void OnLoadTemplateClick(object sender, RoutedEventArgs e)
    {
        if (CronTemplateCombo.SelectedItem is not ComboBoxItem { Tag: string tid })
            return;
        ApplyTemplateById(tid);
    }

    private void ApplyTemplateById(string tid)
    {
        var tmpl = cachedTemplates.FirstOrDefault(t => string.Equals(t.Str("id"), tid, StringComparison.OrdinalIgnoreCase));
        if (tmpl.ValueKind != JsonValueKind.Object)
            return;

        editingJobId = null;
        editingTemplateId = tid;
        CronNameBox.Text = tmpl.Str("title", tid);
        SelectComboTag(CronKindCombo, tmpl.Str("defaultScheduleKind", "interval"));
        int mins = (int)(tmpl.Num("defaultIntervalMinutes") ?? 60);
        CronIntervalBox.Text = Math.Max(1, mins).ToString();
        CronTimeBox.Text = tmpl.Str("defaultTimeOfDay", "03:00");

        string cmd = tmpl.Str("commandTemplate", "");
        foreach (var param in tmpl.Items("parameters"))
        {
            string key = param.Str("key");
            string def = param.Str("defaultValue");
            if (!string.IsNullOrWhiteSpace(key))
                cmd = cmd.Replace("{{" + key + "}}", def, StringComparison.Ordinal);
        }
        CronCommandBox.Text = cmd;
        CronEnabledCheck.IsChecked = true;
        WorkersSelector.SelectedItem = TabCronJobsItem;
        ShowStatus(InfoBarSeverity.Informational, "Đã nạp mẫu tác vụ", "Chỉnh tham số trong lệnh nếu cần rồi bấm 'Lưu & Ký SHA-256'.");
    }

    private void OnCronResetEditorClick(object sender, RoutedEventArgs e)
    {
        editingJobId = null;
        editingTemplateId = null;
        CronNameBox.Text = "";
        CronCommandBox.Text = "";
        CronIntervalBox.Text = "60";
        CronTimeBox.Text = "03:00";
        SelectComboTag(CronKindCombo, "interval");
        SelectComboTag(CronPolicyCombo, "run_latest_once");
        CronEnabledCheck.IsChecked = true;
    }

    private async void OnCronSaveClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string name = CronNameBox.Text.Trim();
            string cmd = CronCommandBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(cmd))
            {
                ShowStatus(InfoBarSeverity.Warning, "Thiếu thông tin", "Vui lòng nhập Tên tác vụ và Lệnh Shell.");
                return;
            }

            string kind = (CronKindCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "interval";
            string policy = (CronPolicyCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "run_latest_once";
            int interval = int.TryParse(CronIntervalBox.Text, out int iv) ? Math.Clamp(iv, 1, 525600) : 60;
            string tod = string.IsNullOrWhiteSpace(CronTimeBox.Text) ? "03:00" : CronTimeBox.Text.Trim();

            var req = new CronJobUpsertDto(
                Id: editingJobId,
                Name: name,
                Enabled: CronEnabledCheck.IsChecked == true,
                TemplateId: editingTemplateId,
                ShellCommand: cmd,
                WorkingDirectory: null,
                ScheduleKind: kind,
                IntervalMinutes: interval,
                TimeOfDay: tod,
                DaysOfWeek: [1, 2, 3, 4, 5, 6, 0],
                DayOfMonth: 1,
                RunAtUtc: null,
                MissedRunPolicy: policy,
                GraceWindowSeconds: 900,
                TimeoutSeconds: 60,
                NotifyOnFinish: CronNotifyFinishCheck.IsChecked == true,
                NotifyOnError: CronNotifyErrorCheck.IsChecked != false,
                ApproveCommand: true);

            var saved = await daemon.CallAsync(DaemonOperations.CronJobUpsert, req);
            editingJobId = saved.Str("id");
            ShowStatus(InfoBarSeverity.Success, "Đã lưu & ký SHA-256", $"Tác vụ '{name}' sẵn sàng đồng bộ sang iPhone.");
            await RefreshCronAsync();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Lỗi lưu tác vụ Cron", ex.Message);
        }
    }

    private async void OnCronSyncClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var res = await daemon.CallAsync(DaemonOperations.CronSync);
            bool synced = res.Bool("synced");
            if (synced)
            {
                ShowStatus(InfoBarSeverity.Success, "Đã đồng bộ sang iPhone", $"Đã ghi {res.Str("syncedCount", "0")} tác vụ vào backthread_crond trên iPhone.");
            }
            else
            {
                ShowStatus(InfoBarSeverity.Warning, "Chưa thể đồng bộ sang iPhone", res.Str("error", "Hãy kết nối iPhone BackThread trước."));
            }
            await RefreshCronAsync();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Lỗi đồng bộ Cron", ex.Message);
        }
    }

    private async void OnCronFetchLogsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var res = await daemon.CallAsync(DaemonOperations.CronLogsFetch, new CronLogsFetchDto(20));
            bool ok = res.Bool("syncedFromPeer");
            RenderLogs(res.Items("logs").ToArray());
            ShowStatus(
                ok ? InfoBarSeverity.Success : InfoBarSeverity.Informational,
                ok ? "Đã tải nhật ký mới nhất từ iPhone" : "Đang hiện nhật ký đã lưu trên PC",
                res.Str("error", $"Thư mục iPhone: {res.Str("dataDirectory", "/var/mobile/Library/Application Support/BackThread/cron")}"));
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Lỗi tải nhật ký iPhone", ex.Message);
        }
    }

    private async void OnCronDrainAlertsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var res = await daemon.CallAsync(DaemonOperations.CronAlertsDrain);
            var alerts = res.Items("alerts").ToArray();
            if (!res.Bool("drained"))
            {
                ShowStatus(InfoBarSeverity.Warning, "Chưa kéo được thông báo", res.Str("error", "Hãy kết nối iPhone BackThread trước."));
                return;
            }
            if (alerts.Length == 0)
            {
                ShowStatus(InfoBarSeverity.Informational, "Không có thông báo tồn đọng", "Mọi kết quả Cron 24/7 trên iPhone đã được cập nhật.");
                return;
            }
            string summary = string.Join(" · ", alerts.Select(a => $"{a.Str("jobName")} (exit {a.Str("exitCode")})"));
            ShowStatus(InfoBarSeverity.Success, $"Đã nhận {alerts.Length} thông báo từ iPhone", summary);
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Lỗi kéo thông báo", ex.Message);
        }
    }

    private async Task RunJobNowAsync(string jobId)
    {
        try
        {
            WorkersSelector.SelectedItem = TabCronLogsItem;
            CronLiveOutputText.Text = $"Đang gửi lệnh chạy thử '{jobId}' sang iPhone...";
            var res = await daemon.CallAsync(DaemonOperations.CronRunNow, new CronRunNowDto(jobId));
            string err = res.Str("error", "");
            if (res.TryGetProperty("log", out var logEl) && logEl.ValueKind == JsonValueKind.Object)
            {
                int exit = (int)(logEl.Num("exitCode") ?? -1);
                string stdout = logEl.Str("stdout", "");
                string stderr = logEl.Str("stderr", "");
                string blocked = logEl.Str("blockedReason", "");
                CronLiveOutputText.Text =
                    $"[{logEl.Str("jobName", jobId)}] exit={exit} · {logEl.Str("durationMs", "0")} ms\n" +
                    (string.IsNullOrWhiteSpace(blocked) ? "" : $"BLOCKED: {blocked}\n") +
                    (string.IsNullOrWhiteSpace(stdout) ? "" : $"STDOUT:\n{stdout}\n") +
                    (string.IsNullOrWhiteSpace(stderr) ? "" : $"STDERR:\n{stderr}");
            }
            else
            {
                CronLiveOutputText.Text = string.IsNullOrWhiteSpace(err) ? "Không có phản hồi từ iPhone." : $"Lỗi: {err}";
            }
            await RefreshCronAsync();
        }
        catch (Exception ex)
        {
            CronLiveOutputText.Text = "Lỗi chạy thử: " + ex.Message;
        }
    }

    private async Task ConfirmDeleteJobAsync(string jobId, string jobName)
    {
        var dialog = new ContentDialog
        {
            Title = "Xóa tác vụ Cron?",
            Content = $"Bạn có chắc muốn xóa tác vụ '{jobName}' khỏi lịch Cron 24/7?",
            PrimaryButtonText = "Xóa tác vụ",
            CloseButtonText = "Hủy",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        await daemon.CallAsync(DaemonOperations.CronJobDelete, new CronJobDeleteDto(jobId));
        if (editingJobId == jobId) editingJobId = null;
        ShowStatus(InfoBarSeverity.Informational, "Đã xóa tác vụ", $"Đã xóa '{jobName}'. Bấm 'Đồng bộ sang iPhone' để cập nhật daemon.");
        await RefreshCronAsync();
    }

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
        await RefreshCronAsync();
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
            GpuSummaryText.Text = firstGpu.ValueKind == JsonValueKind.Object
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

    private async Task RefreshCronAsync()
    {
        try
        {
            var snap = await daemon.CallAsync(DaemonOperations.CronStatus);
            CronSyncStatusText.Text = snap.Str("lastSyncMessage", "Chưa đồng bộ");

            cachedTemplates = snap.Items("templates").ToArray();
            if (CronTemplateCombo.Items.Count == 0 && cachedTemplates.Length > 0)
            {
                foreach (var t in cachedTemplates)
                {
                    CronTemplateCombo.Items.Add(new ComboBoxItem
                    {
                        Content = $"[{t.Str("categoryLabel")}] {t.Str("title")}",
                        Tag = t.Str("id")
                    });
                }
                CronTemplateCombo.SelectedIndex = 0;
                RenderTemplateCatalog(cachedTemplates);
            }

            RenderJobs(snap.Items("summaries").ToArray());
            RenderLogs(snap.Items("logs").ToArray());
        }
        catch (Exception ex)
        {
            CronSyncStatusText.Text = "Không thể tải trạng thái Cron: " + ex.Message;
        }
    }

    private void RenderTemplateCatalog(JsonElement[] templates)
    {
        CronTemplatesCatalogPanel.Children.Clear();
        foreach (var t in templates)
        {
            string tid = t.Str("id");
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel { Spacing = 2 };
            info.Children.Add(new TextBlock
            {
                Text = $"[{t.Str("categoryLabel")}] {t.Str("title")}",
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
            });
            info.Children.Add(new TextBlock
            {
                Text = t.Str("description"),
                Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"],
                TextWrapping = TextWrapping.Wrap
            });
            row.Children.Add(info);

            var useBtn = new Button { Content = "Dùng mẫu này" };
            useBtn.Click += (_, _) => ApplyTemplateById(tid);
            Grid.SetColumn(useBtn, 1);
            row.Children.Add(useBtn);

            CronTemplatesCatalogPanel.Children.Add(row);
        }
    }

    private void RenderJobs(JsonElement[] summaries)
    {
        CronJobsPanel.Children.Clear();
        if (summaries.Length == 0)
        {
            CronJobsPanel.Children.Add(new TextBlock
            {
                Text = "Chưa có tác vụ Cron nào. Chọn ở tab 'Thư viện 9 mẫu' hoặc nhập lệnh phía trên rồi bấm 'Lưu & Ký SHA-256'.",
                Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"],
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        foreach (var summary in summaries)
        {
            var job = summary.TryGetProperty("job", out var jEl) ? jEl : summary;
            string jid = job.Str("id");
            string name = job.Str("name");
            bool enabled = job.Bool("enabled");
            string kind = job.Str("scheduleKind", "interval");
            int iv = (int)(job.Num("intervalMinutes") ?? 60);
            string tod = job.Str("timeOfDay", "03:00");
            string sha = job.Str("approvedSha256", "");
            string shaShort = sha.Length >= 8 ? sha[..8] : "unsigned";
            string schedDesc = kind == "interval" ? $"Mỗi {iv} phút" : $"{kind} lúc {tod}";
            string nextDue = summary.Str("nextDueUtc", "—");

            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel { Spacing = 2 };
            info.Children.Add(new TextBlock
            {
                Text = $"{(enabled ? "●" : "○")} {name}  ({schedDesc})",
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
            });
            info.Children.Add(new TextBlock
            {
                Text = $"SHA-256: {shaShort} · Kế tiếp: {nextDue} · {job.Str("shellCommand")}",
                Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"],
                TextWrapping = TextWrapping.Wrap
            });
            Grid.SetColumn(info, 0);
            row.Children.Add(info);

            var editBtn = new Button { Content = "Sửa" };
            editBtn.Click += (_, _) =>
            {
                editingJobId = jid;
                editingTemplateId = job.Str("templateId", "");
                CronNameBox.Text = name;
                CronCommandBox.Text = job.Str("shellCommand", "");
                CronIntervalBox.Text = Math.Max(1, iv).ToString();
                CronTimeBox.Text = tod;
                CronEnabledCheck.IsChecked = enabled;
                SelectComboTag(CronKindCombo, kind);
                SelectComboTag(CronPolicyCombo, job.Str("missedRunPolicy", "run_latest_once"));
            };
            Grid.SetColumn(editBtn, 1);
            row.Children.Add(editBtn);

            var runBtn = new Button { Content = "Chạy thử ngay" };
            runBtn.Click += async (_, _) => await RunJobNowAsync(jid);
            Grid.SetColumn(runBtn, 2);
            row.Children.Add(runBtn);

            var delBtn = new Button { Content = "Xóa" };
            delBtn.Click += async (_, _) => await ConfirmDeleteJobAsync(jid, name);
            Grid.SetColumn(delBtn, 3);
            row.Children.Add(delBtn);

            CronJobsPanel.Children.Add(row);
        }
    }

    private void RenderLogs(JsonElement[] logItems)
    {
        CronLogsPanel.Children.Clear();
        foreach (var item in logItems.Take(10))
        {
            int exit = (int)(item.Num("exitCode") ?? -1);
            string statusIcon = exit == 0 ? "✓" : "✗";
            string outPreview = item.Str("stdout", "");
            if (outPreview.Length > 240) outPreview = outPreview[..240] + "...";
            string blocked = item.Str("blockedReason", "");
            string summary = $"{statusIcon} [{item.Str("finishedAtUtc", "")}] {item.Str("jobName")} ({item.Str("triggeredBy")}) exit={exit} ({item.Str("durationMs", "0")}ms)";
            if (!string.IsNullOrWhiteSpace(blocked)) summary += $"\n  BLOCKED: {blocked}";
            else if (!string.IsNullOrWhiteSpace(outPreview)) summary += $"\n  {outPreview.Replace("\n", " | ")}";

            CronLogsPanel.Children.Add(new TextBlock
            {
                Text = summary,
                Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"],
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap
            });
        }
    }

    private static void SelectComboTag(ComboBox combo, string tag)
    {
        foreach (object item in combo.Items)
        {
            if (item is ComboBoxItem cbi &&
                cbi.Tag is string t &&
                string.Equals(t, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = cbi;
                return;
            }
        }
    }

    private void SelectProfile(string profile)
    {
        updatingProfile = true;
        try
        {
            SelectComboTag(PowerProfileCombo, profile);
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
