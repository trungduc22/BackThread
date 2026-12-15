namespace BackThread.Host.Cron;

/// <summary>
/// 3 Built-in iPhone Shell &amp; Cron Template Libraries:
/// 1) Mạng &amp; Web Automation
/// 2) Media, File &amp; Git/Dev ban đêm
/// 3) Bảo trì hệ thống iOS (tích hợp JetSlim)
/// </summary>
public static class CronTemplateCatalog
{
    public static readonly CronTemplateDescriptor[] All =
    [
        // 1. Mạng & Web Automation (network)
        new(
            Id: "net.http_webhook",
            Category: "network",
            CategoryLabel: "Mạng & Web Automation",
            Title: "HTTP Webhook / Check-in API",
            Description: "Gọi HTTP GET/POST hoặc webhook check-in định kỳ thẳng từ iPhone 24/7.",
            DefaultScheduleKind: "daily",
            DefaultIntervalMinutes: 1440,
            DefaultTimeOfDay: "08:00",
            CommandTemplate: "curl -fsSL -m 20 -X {{METHOD}} \"{{URL}}\"",
            Parameters:
            [
                new("METHOD", "HTTP Method", "POST", "GET hoặc POST"),
                new("URL", "Webhook / API URL", "https://httpbin.org/post", "https://...")
            ]),
        new(
            Id: "net.uptime_monitor",
            Category: "network",
            CategoryLabel: "Mạng & Web Automation",
            Title: "Giám sát Uptime Website / Server",
            Description: "Kiểm tra HTTP status định kỳ, trả exit code lỗi nếu dịch vụ sập để báo về PC/OmniPush.",
            DefaultScheduleKind: "interval",
            DefaultIntervalMinutes: 15,
            DefaultTimeOfDay: "00:00",
            CommandTemplate: """CODE=$(curl -s -o /dev/null -w "%{http_code}" -m 15 "{{URL}}"); echo "HTTP $CODE {{URL}}"; [ "$CODE" -ge 200 ] && [ "$CODE" -lt 400 ]""",
            Parameters:
            [
                new("URL", "URL cần theo dõi", "https://github.com", "https://example.com/health")
            ]),
        new(
            Id: "net.rss_price_watch",
            Category: "network",
            CategoryLabel: "Mạng & Web Automation",
            Title: "Theo dõi RSS / Giá / Thay đổi trang Web",
            Description: "So sánh SHA-256 nội dung trang/RSS với lần trước, thông báo khi có thay đổi mới.",
            DefaultScheduleKind: "interval",
            DefaultIntervalMinutes: 30,
            DefaultTimeOfDay: "00:00",
            CommandTemplate: """STATE="/tmp/bt_watch_{{KEY}}.sha"; CUR=$(curl -fsSL -m 20 "{{URL}}" | shasum -a 256 | awk '{print $1}'); PREV=$(cat "$STATE" 2>/dev/null || true); if [ "$CUR" != "$PREV" ]; then echo "$CUR" > "$STATE"; echo "CHANGED {{URL}} -> $CUR"; else echo "UNCHANGED"; fi""",
            Parameters:
            [
                new("KEY", "Mã lưu cache", "feed1", "ví dụ: shopee_deal"),
                new("URL", "URL RSS / Trang web", "https://news.ycombinator.com/rss", "https://...")
            ]),

        // 2. Media, File & Git/Dev ban đêm (media_dev)
        new(
            Id: "dev.ytdlp_nightly",
            Category: "media_dev",
            CategoryLabel: "Media, File & Dev ban đêm",
            Title: "Tải video / nhạc ban đêm (yt-dlp)",
            Description: "Tự động tải playlist hoặc video chờ bằng yt-dlp về bộ nhớ iPhone lúc nửa đêm.",
            DefaultScheduleKind: "daily",
            DefaultIntervalMinutes: 1440,
            DefaultTimeOfDay: "02:30",
            CommandTemplate: """mkdir -p "{{DEST}}" && yt-dlp -P "{{DEST}}" -f "best[height<=720]/best" --no-mtime --download-archive "{{DEST}}/.archive.txt" "{{URL}}" """,
            Parameters:
            [
                new("URL", "Link Video / Playlist", "https://www.youtube.com/watch?v=dQw4w9WgXcQ", "https://youtube.com/..."),
                new("DEST", "Thư mục lưu trên iPhone", "/var/mobile/Media/Downloads/BackThread", "/var/mobile/...")
            ]),
        new(
            Id: "dev.github_ci_check",
            Category: "media_dev",
            CategoryLabel: "Media, File & Dev ban đêm",
            Title: "Kiểm tra GitHub Release & CI mới",
            Description: "Theo dõi tag Release & workflow run mới nhất của repo GitHub ngay trên iPhone.",
            DefaultScheduleKind: "interval",
            DefaultIntervalMinutes: 60,
            DefaultTimeOfDay: "00:00",
            CommandTemplate: """echo "=== {{REPO}} ==="; curl -fsSL -m 15 "https://api.github.com/repos/{{REPO}}/releases/latest" | grep -E '"tag_name"|"published_at"' | head -n 4; curl -fsSL -m 15 "https://api.github.com/repos/{{REPO}}/actions/runs?per_page=1" | grep -E '"name"|"status"|"conclusion"' | head -n 4""",
            Parameters:
            [
                new("REPO", "Owner/Repo GitHub", "trungduc22/BackThread", "owner/repo")
            ]),
        new(
            Id: "dev.folder_backup",
            Category: "media_dev",
            CategoryLabel: "Media, File & Dev ban đêm",
            Title: "Backup thư mục cục bộ xoay vòng",
            Description: "Nén thư mục dữ liệu trên iPhone thành .tar.gz theo ngày, tự giữ N bản gần nhất.",
            DefaultScheduleKind: "daily",
            DefaultIntervalMinutes: 1440,
            DefaultTimeOfDay: "03:30",
            CommandTemplate: """mkdir -p "{{BACKUP_DIR}}"; OUT="{{BACKUP_DIR}}/backup-$(date +%Y%m%d-%H%M).tar.gz"; tar -czf "$OUT" -C "{{SRC_DIR}}" . && ls -1t "{{BACKUP_DIR}}"/backup-*.tar.gz | tail -n +$(({{KEEP}}+1)) | xargs -r rm -f && echo "Backed up -> $OUT" """,
            Parameters:
            [
                new("SRC_DIR", "Thư mục nguồn", "/var/mobile/Library/Application Support/BackThread", "/var/mobile/..."),
                new("BACKUP_DIR", "Thư mục lưu backup", "/var/mobile/Media/Backups/BackThread", "/var/mobile/Media/Backups"),
                new("KEEP", "Số bản giữ lại", "5", "5")
            ]),

        // 3. Bảo trì hệ thống iOS & JetSlim (ios_system)
        new(
            Id: "ios.jetslim_cleanup",
            Category: "ios_system",
            CategoryLabel: "Bảo trì iOS & JetSlim",
            Title: "Dọn cache tạm & tối ưu RAM định kỳ",
            Description: "Xóa log/cache tạm > 3 ngày trong /tmp & Caches, kiểm tra tiến trình nặng cho máy cắm bàn 24/7.",
            DefaultScheduleKind: "daily",
            DefaultIntervalMinutes: 1440,
            DefaultTimeOfDay: "04:00",
            CommandTemplate: """find /tmp -maxdepth 1 -type f -name 'bt_*' -mtime +3 -delete 2>/dev/null || true; rm -rf /var/mobile/Library/Caches/com.apple.CacheDelete* 2>/dev/null || true; echo "Uptime:"; uptime; df -h /private/var""",
            Parameters: []),
        new(
            Id: "ios.battery_thermal",
            Category: "ios_system",
            CategoryLabel: "Bảo trì iOS & JetSlim",
            Title: "Kiểm tra pin, sạc & tải hệ thống",
            Description: "Ghi log dung lượng đĩa, uptime và trạng thái tiến trình backthread/jetslim cho iPhone cắm bàn.",
            DefaultScheduleKind: "interval",
            DefaultIntervalMinutes: 60,
            DefaultTimeOfDay: "00:00",
            CommandTemplate: """date -u; uptime; df -h /private/var; ps aux | grep -E 'backthread|JetSlim|SpringBoard' | grep -v grep || true""",
            Parameters: []),
        new(
            Id: "ios.daily_health",
            Category: "ios_system",
            CategoryLabel: "Bảo trì iOS & JetSlim",
            Title: "Báo cáo sức khỏe máy hàng ngày",
            Description: "Tổng hợp trạng thái ổ đĩa, bộ nhớ log cron, và lịch trình hoạt động cuối ngày.",
            DefaultScheduleKind: "daily",
            DefaultIntervalMinutes: 1440,
            DefaultTimeOfDay: "22:00",
            CommandTemplate: """echo "=== iOS Daily Health ==="; hostname; uptime; df -h / /private/var; ls -lh "/var/mobile/Library/Application Support/BackThread/cron" 2>/dev/null || true""",
            Parameters: [])
    ];

    public static CronTemplateDescriptor? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        foreach (var t in All)
        {
            if (string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase))
                return t;
        }
        return null;
    }

    public static string RenderCommand(string templateId, IReadOnlyDictionary<string, string>? values = null)
    {
        var t = FindById(templateId)
            ?? throw new ArgumentException($"Unknown cron template '{templateId}'.", nameof(templateId));

        string rendered = t.CommandTemplate;
        foreach (var param in t.Parameters)
        {
            string val = param.DefaultValue;
            if (values is not null && values.TryGetValue(param.Key, out string? supplied) && !string.IsNullOrWhiteSpace(supplied))
                val = supplied.Trim();
            rendered = rendered.Replace("{{" + param.Key + "}}", val, StringComparison.Ordinal);
        }
        return rendered.Trim();
    }
}
