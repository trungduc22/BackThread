using System.Globalization;
using System.Text.Json;

namespace BackThread.App.Services;

public enum AppLanguagePreference
{
    System,
    English,
    Vietnamese
}

internal sealed record UiPrefs(string Language);

public sealed class LocalizationService
{
    private readonly string settingsPath;
    private AppLanguagePreference preference;

    public LocalizationService(string? settingsPath = null)
    {
        this.settingsPath = settingsPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BackThread",
            "ui-settings.json");
        preference = LoadPreference(this.settingsPath);
    }

    public event EventHandler? LanguageChanged;

    public AppLanguagePreference Preference => preference;

    public string EffectiveLanguageCode => preference switch
    {
        AppLanguagePreference.Vietnamese => "vi",
        AppLanguagePreference.English => "en",
        _ => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("vi", StringComparison.OrdinalIgnoreCase) ? "vi" : "en"
    };

    public bool IsVietnamese => EffectiveLanguageCode == "vi";

    public void SetPreference(AppLanguagePreference newPreference)
    {
        if (preference == newPreference)
            return;
        preference = newPreference;
        SavePreference(settingsPath, preference);
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    public string T(string key)
    {
        var dict = IsVietnamese ? Vi : En;
        if (dict.TryGetValue(key, out string? val))
            return val;
        if (En.TryGetValue(key, out string? fallback))
            return fallback;
        return key;
    }

    public string F(string key, params object[] args) =>
        string.Format(CultureInfo.CurrentCulture, T(key), args);

    public static IReadOnlyList<string> GetMissingVietnameseKeys() =>
        En.Keys.Where(k => !Vi.ContainsKey(k) || string.IsNullOrWhiteSpace(Vi[k])).OrderBy(k => k).ToList();

    public static IReadOnlyList<string> GetMissingEnglishKeys() =>
        Vi.Keys.Where(k => !En.ContainsKey(k) || string.IsNullOrWhiteSpace(En[k])).OrderBy(k => k).ToList();

    public static int TotalKeys => En.Count;

    private static AppLanguagePreference LoadPreference(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var p = JsonSerializer.Deserialize(File.ReadAllText(path), AppJsonContext.Default.UiPrefs);
                return p?.Language?.ToLowerInvariant() switch
                {
                    "vi" or "vietnamese" => AppLanguagePreference.Vietnamese,
                    "en" or "english" => AppLanguagePreference.English,
                    _ => AppLanguagePreference.System
                };
            }
        }
        catch { }
        return AppLanguagePreference.System;
    }

    private static void SavePreference(string path, AppLanguagePreference pref)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string code = pref switch
            {
                AppLanguagePreference.Vietnamese => "vi",
                AppLanguagePreference.English => "en",
                _ => "system"
            };
            File.WriteAllText(path, JsonSerializer.Serialize(new UiPrefs(code), AppJsonContext.Default.UiPrefs));
        }
        catch { }
    }

    private static readonly Dictionary<string, string> En = new(StringComparer.Ordinal)
    {
        // App & Navigation
        ["app.title"] = "BackThread",
        ["nav.overview"] = "Home",
        ["nav.devices"] = "Devices",
        ["nav.mesh"] = "Mesh & KVM",
        ["nav.connection"] = "Connection",
        ["nav.audio"] = "Audio",
        ["nav.media"] = "Media & PiP",
        ["nav.notifications"] = "Notifications",
        ["nav.deck"] = "Deck",
        ["nav.workers"] = "Workers & Rules",
        ["nav.advanced"] = "Advanced",

        // Common buttons & states
        ["common.refresh"] = "Refresh",
        ["common.save"] = "Save",
        ["common.cancel"] = "Cancel",
        ["common.delete"] = "Delete",
        ["common.duplicate"] = "Duplicate",
        ["common.edit"] = "Edit",
        ["common.add"] = "Add",
        ["common.apply"] = "Apply",
        ["common.done"] = "Done",
        ["common.close"] = "Close",
        ["common.enabled"] = "Enabled",
        ["common.disabled"] = "Disabled",
        ["common.connected"] = "Connected",
        ["common.offline"] = "Offline",
        ["common.yes"] = "Yes",
        ["common.no"] = "No",

        // Devices & Pairing
        ["devices.title"] = "Devices & Pairing",
        ["devices.subtitle"] = "Manage trusted iPhones connected over USB or Wi-Fi TLS.",
        ["devices.pair_qr"] = "Pair new iPhone (QR)",
        ["devices.empty"] = "No paired devices yet. Connect via USB cable or select Pair new iPhone (QR).",
        ["devices.revoked_badge"] = "Revoked",
        ["devices.simulated_badge"] = "Simulated",
        ["devices.revoke"] = "Revoke",
        ["devices.remove"] = "Remove Device",
        ["devices.revoke.title"] = "Revoke {0}?",
        ["devices.revoke.body"] = "This device will be disconnected immediately and must pair again before reconnecting.",
        ["devices.revoke.success"] = "Device revoked",
        ["devices.revoke.success_body"] = "{0} has been revoked.",
        ["devices.remove.title"] = "Remove {0}?",
        ["devices.remove.body"] = "This revokes trust, ends any active session, and removes the device from your list. Fresh pairing will be required to reconnect.",
        ["devices.remove.success"] = "Device removed",
        ["devices.remove.success_body"] = "{0} has been permanently removed from your device list.",
        ["devices.load_error"] = "Unable to load devices",
        ["devices.pair_title"] = "Pair iPhone over Wi-Fi",
        ["devices.pair_failed"] = "Pairing failed",

        // Audio, Output Modes & Latency Sync
        ["audio.title"] = "Audio",
        ["audio.subtitle"] = "Switch between iPhone, PC, or dual output, mix per-app volume, and calibrate playback delay.",
        ["audio.mode.phone"] = "iPhone Only",
        ["audio.mode.both"] = "Both",
        ["audio.mode.pc"] = "PC Only",
        ["audio.mode.header"] = "Audio & Output Routing",
        ["audio.mode.desc"] = "Play Windows audio on your iPhone speakers, keep it on PC, or play on both simultaneously.",
        ["audio.sync.title"] = "Audio Latency Sync",
        ["audio.sync.subtitle"] = "Measure network clock offset & jitter and fine-tune iPhone playback timing.",
        ["audio.sync.test_beep"] = "Play sync test beep",
        ["audio.sync.beep_started"] = "Playing 6 calibration clicks on PC audio output…",
        ["audio.sync.reset"] = "Reset 0 ms",
        ["audio.sync.both_note"] = "In Both mode, Windows speakers lead iPhone by ~{0:0} ms because loopback captures audio after PC rendering. Use iPhone Only for echo-free listening, or adjust the slider for video/multi-iPhone lip sync.",
        ["overview.subtitle"] = "Auto-connect over USB or local Wi-Fi.",
        ["overview.pair_cta"] = "Pair iPhone",
        ["overview.audio_cta"] = "Audio & Sync",
        ["overview.quick_actions"] = "Quick actions",
        ["overview.quick.notifications"] = "Notification sync (OmniPush)",
        ["overview.quick.notifications_desc"] = "Forward alerts to iPhone without APNs",
        ["overview.quick.deck"] = "Stream Deck",
        ["overview.quick.deck_desc"] = "Trigger PC shortcuts from iPhone",
        ["overview.quick.pair"] = "Pair a new device",
        ["overview.quick.pair_desc"] = "Scan QR code or plug in USB",
        ["overview.quick.media"] = "Media & PiP handoff",
        ["overview.quick.media_desc"] = "Send video or now-playing controls",
        ["settings.notifications_desc"] = "Windows listener and OmniPush LAN/Cloudflare relay pairing",
        ["settings.workers_desc"] = "Power profiles, automation rules, and compute offload",
        ["settings.advanced_desc"] = "Daemon service controls, SSH setup, and configuration",

        // Stream Deck
        ["deck.title"] = "Stream Deck",
        ["deck.subtitle"] = "Fast-access native action tiles synced to your PC and iPhone.",
        ["deck.profile"] = "Profile",
        ["deck.page"] = "Page",
        ["deck.layout"] = "Grid",
        ["deck.add_tile"] = "Add Action",
        ["deck.new_profile"] = "New Profile",
        ["deck.new_page"] = "New Page",
        ["deck.preset"] = "Apply Preset",
        ["deck.export"] = "Export",
        ["deck.import"] = "Import",
        ["deck.edit_tile"] = "Edit Action Tile",
        ["deck.tile_title"] = "Title",
        ["deck.tile_subtitle"] = "Subtitle",
        ["deck.tile_action"] = "Action",
        ["deck.tile_param"] = "Parameter (path, URL, page, mode, or hotkey)",
        ["deck.tile_color"] = "Accent Color",
        ["deck.tile_glyph"] = "Icon",
        ["deck.move_left"] = "Move Left",
        ["deck.move_right"] = "Move Right",
        ["deck.running"] = "Running…",
        ["deck.saved"] = "Stream Deck saved",
        ["deck.preset_applied"] = "Preset added as profile",
        ["deck.empty_page"] = "No action tiles on this page. Click Add Action to create one.",

        // Advanced, Language & Diagnostics
        ["advanced.title"] = "Advanced & Updates",
        ["advanced.language.title"] = "Language",
        ["advanced.language.desc"] = "Choose the display language for BackThread (changes immediately without restarting the daemon).",
        ["advanced.language.system"] = "Follow system language",
        ["advanced.language.en"] = "English",
        ["advanced.language.vi"] = "Tiếng Việt",
        ["advanced.diagnostics.title"] = "Runtime & Installation Diagnostics",
        ["advanced.diagnostics.copy"] = "Copy Diagnostic Report",
        ["advanced.diagnostics.copied"] = "Diagnostic report copied to clipboard",
        ["advanced.shutdown.title"] = "Stop BackThread daemon?",
        ["advanced.shutdown.body"] = "Stopping the daemon will end active USB/Wi-Fi streaming and close BackThread.",
        ["advanced.shutdown.confirm"] = "Stop daemon",
        ["update.available.title"] = "Update available",
        ["update.available.body"] = "BackThread v{0} is available. Open Advanced to download and install."
    };

    private static readonly Dictionary<string, string> Vi = new(StringComparer.Ordinal)
    {
        // App & Navigation
        ["app.title"] = "BackThread",
        ["nav.overview"] = "Trang chủ",
        ["nav.devices"] = "Thiết bị",
        ["nav.mesh"] = "Mesh & KVM",
        ["nav.connection"] = "Kết nối",
        ["nav.audio"] = "Âm thanh",
        ["nav.media"] = "Phương tiện & PiP",
        ["nav.notifications"] = "Thông báo",
        ["nav.deck"] = "Phím tắt",
        ["nav.workers"] = "Tác vụ & Quy tắc",
        ["nav.advanced"] = "Nâng cao",

        // Common buttons & states
        ["common.refresh"] = "Làm mới",
        ["common.save"] = "Lưu",
        ["common.cancel"] = "Hủy",
        ["common.delete"] = "Xóa",
        ["common.duplicate"] = "Nhân bản",
        ["common.edit"] = "Chỉnh sửa",
        ["common.add"] = "Thêm",
        ["common.apply"] = "Áp dụng",
        ["common.done"] = "Xong",
        ["common.close"] = "Đóng",
        ["common.enabled"] = "Đang bật",
        ["common.disabled"] = "Đang tắt",
        ["common.connected"] = "Đã kết nối",
        ["common.offline"] = "Ngoại tuyến",
        ["common.yes"] = "Có",
        ["common.no"] = "Không",

        // Devices & Pairing
        ["devices.title"] = "Thiết bị & Ghép đôi",
        ["devices.subtitle"] = "Quản lý các iPhone tin cậy kết nối qua USB hoặc Wi-Fi TLS.",
        ["devices.pair_qr"] = "Ghép đôi iPhone mới (QR)",
        ["devices.empty"] = "Chưa có thiết bị nào được ghép đôi. Kết nối qua cáp USB hoặc chọn Ghép đôi iPhone mới (QR).",
        ["devices.revoked_badge"] = "Đã thu hồi",
        ["devices.simulated_badge"] = "Mô phỏng",
        ["devices.revoke"] = "Thu hồi",
        ["devices.remove"] = "Xóa thiết bị",
        ["devices.revoke.title"] = "Thu hồi {0}?",
        ["devices.revoke.body"] = "Thiết bị này sẽ bị ngắt kết nối ngay lập tức và phải ghép đôi lại trước khi kết nối.",
        ["devices.revoke.success"] = "Đã thu hồi thiết bị",
        ["devices.revoke.success_body"] = "Đã thu hồi quyền truy cập của {0}.",
        ["devices.remove.title"] = "Xóa thiết bị {0}?",
        ["devices.remove.body"] = "Thao tác này sẽ thu hồi quyền tin cậy, ngắt phiên đang hoạt động và xóa thiết bị khỏi danh sách. Cần ghép đôi mới để kết nối lại.",
        ["devices.remove.success"] = "Đã xóa thiết bị",
        ["devices.remove.success_body"] = "Đã xóa vĩnh viễn {0} khỏi danh sách thiết bị.",
        ["devices.load_error"] = "Không thể tải danh sách thiết bị",
        ["devices.pair_title"] = "Ghép đôi iPhone qua Wi-Fi",
        ["devices.pair_failed"] = "Ghép đôi thất bại",

        // Audio, Output Modes & Latency Sync
        ["audio.title"] = "Âm thanh",
        ["audio.subtitle"] = "Chia đầu ra iPhone / PC / Cả hai, chỉnh âm lượng từng app và đồng bộ độ trễ phát.",
        ["audio.mode.phone"] = "Chỉ iPhone",
        ["audio.mode.both"] = "Cả hai",
        ["audio.mode.pc"] = "Chỉ PC",
        ["audio.mode.header"] = "Âm thanh & Chế độ phát",
        ["audio.mode.desc"] = "Chọn phát âm thanh Windows sang iPhone, giữ trên loa PC hoặc phát song song cả hai.",
        ["audio.sync.title"] = "Đồng bộ độ trễ âm thanh",
        ["audio.sync.subtitle"] = "Đo độ trễ mạng/jitter thực tế và tinh chỉnh thời điểm phát trên iPhone.",
        ["audio.sync.test_beep"] = "Phát tiếng thử đồng bộ",
        ["audio.sync.beep_started"] = "Đang phát 6 nhịp bíp chuẩn trên đầu ra âm thanh PC…",
        ["audio.sync.reset"] = "Đặt lại 0 ms",
        ["audio.sync.both_note"] = "Ở chế độ Cả hai, loa PC luôn đi trước iPhone ~{0:0} ms do Windows chỉ thu loopback sau khi đã phát ra loa. Hãy dùng Chỉ iPhone để nghe không vọng, hoặc chỉnh thanh trượt khi xem video / nhiều iPhone.",
        ["overview.subtitle"] = "Tự động kết nối qua USB và Wi-Fi nội bộ.",
        ["overview.pair_cta"] = "Ghép nối iPhone",
        ["overview.audio_cta"] = "Âm thanh & Độ trễ",
        ["overview.quick_actions"] = "Tiện ích nhanh",
        ["overview.quick.notifications"] = "Đồng bộ thông báo (OmniPush)",
        ["overview.quick.notifications_desc"] = "Chuyển thông báo Windows sang iPhone không cần APNs",
        ["overview.quick.deck"] = "Stream Deck",
        ["overview.quick.deck_desc"] = "Điều khiển phím tắt PC từ iPhone",
        ["overview.quick.pair"] = "Ghép nối thiết bị mới",
        ["overview.quick.pair_desc"] = "Quét mã QR hoặc cắm cáp USB",
        ["overview.quick.media"] = "Phương tiện & PiP",
        ["overview.quick.media_desc"] = "Điều khiển phát nhạc và video sang iPhone",
        ["settings.notifications_desc"] = "Cấu hình nhận thông báo Windows và relay OmniPush LAN/Workers",
        ["settings.workers_desc"] = "Chế độ năng lượng, quy tắc tự động và chia tải xử lý",
        ["settings.advanced_desc"] = "Điều khiển dịch vụ nền, SSH và tệp cấu hình",

        // Stream Deck
        ["deck.title"] = "Bảng điều khiển",
        ["deck.subtitle"] = "Các ô tác vụ nhanh gốc Windows đồng bộ trực tiếp giữa PC và iPhone.",
        ["deck.profile"] = "Hồ sơ",
        ["deck.page"] = "Trang",
        ["deck.layout"] = "Lưới",
        ["deck.add_tile"] = "Thêm tác vụ",
        ["deck.new_profile"] = "Hồ sơ mới",
        ["deck.new_page"] = "Trang mới",
        ["deck.preset"] = "Mẫu có sẵn",
        ["deck.export"] = "Xuất",
        ["deck.import"] = "Nhập",
        ["deck.edit_tile"] = "Chỉnh sửa ô tác vụ",
        ["deck.tile_title"] = "Tiêu đề",
        ["deck.tile_subtitle"] = "Phụ đề",
        ["deck.tile_action"] = "Tác vụ",
        ["deck.tile_param"] = "Tham số (đường dẫn, URL, trang, chế độ hoặc phím tắt)",
        ["deck.tile_color"] = "Màu nhấn",
        ["deck.tile_glyph"] = "Biểu tượng",
        ["deck.move_left"] = "Sang trái",
        ["deck.move_right"] = "Sang phải",
        ["deck.running"] = "Đang chạy…",
        ["deck.saved"] = "Đã lưu Bảng điều khiển",
        ["deck.preset_applied"] = "Đã thêm mẫu thành hồ sơ mới",
        ["deck.empty_page"] = "Trang này chưa có ô tác vụ nào. Nhấn Thêm tác vụ để tạo mới.",

        // Advanced, Language & Diagnostics
        ["advanced.title"] = "Nâng cao & Cập nhật",
        ["advanced.language.title"] = "Ngôn ngữ",
        ["advanced.language.desc"] = "Chọn ngôn ngữ hiển thị cho BackThread (áp dụng ngay lập tức mà không cần khởi động lại daemon).",
        ["advanced.language.system"] = "Theo ngôn ngữ hệ thống",
        ["advanced.language.en"] = "English",
        ["advanced.language.vi"] = "Tiếng Việt",
        ["advanced.diagnostics.title"] = "Chẩn đoán Runtime & Cài đặt",
        ["advanced.diagnostics.copy"] = "Sao chép báo cáo chẩn đoán",
        ["advanced.diagnostics.copied"] = "Đã sao chép báo cáo chẩn đoán vào bảng nhớ tạm",
        ["advanced.shutdown.title"] = "Dừng tiến trình nền BackThread?",
        ["advanced.shutdown.body"] = "Dừng tiến trình nền sẽ ngắt luồng USB/Wi-Fi đang hoạt động và đóng BackThread.",
        ["advanced.shutdown.confirm"] = "Dừng tiến trình",
        ["update.available.title"] = "Có bản cập nhật mới",
        ["update.available.body"] = "BackThread v{0} đã sẵn sàng. Mở mục Nâng cao để tải về và cài đặt."
    };
}
