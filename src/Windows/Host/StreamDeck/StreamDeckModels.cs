using System.Text.Json.Serialization;

namespace BackThread.Host.StreamDeck;

public sealed record StreamDeckConfig
{
    public int SchemaVersion { get; init; } = 1;
    public string ActiveProfileId { get; init; } = "general";
    public List<StreamDeckProfile> Profiles { get; init; } = [];
}

public sealed record StreamDeckProfile
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; init; } = "General";
    public int Columns { get; init; } = 4;
    public int Rows { get; init; } = 3;
    public List<StreamDeckPage> Pages { get; init; } = [];
}

public sealed record StreamDeckPage
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
    public string Title { get; init; } = "Page 1";
    public List<StreamDeckTile> Tiles { get; init; } = [];
}

public sealed record StreamDeckTile
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
    public int Row { get; init; }
    public int Column { get; init; }
    public string Title { get; init; } = "Action";
    public string? Subtitle { get; init; }
    public string IconGlyph { get; init; } = "\uE768";
    public string? AccentHex { get; init; }
    public string ActionType { get; init; } = "media.toggle";
    public Dictionary<string, string> Parameters { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Enabled { get; init; } = true;
}

public sealed record StreamDeckActionDescriptor(
    string ActionType,
    string Category,
    string DisplayName,
    string Description,
    string DefaultGlyph,
    bool RequiresConnectedDevice = false,
    string[]? ParameterKeys = null);

public sealed record StreamDeckExecutionResult(
    string TileId,
    string ActionType,
    bool Success,
    string Message,
    bool? ActiveState = null,
    long DurationMs = 0);

public sealed record RemoteDeckTile(
    string Id,
    int Row,
    int Column,
    string Title,
    string? Subtitle,
    string IconGlyph,
    string? AccentHex,
    string ActionType,
    bool Available);

public sealed record RemoteDeckPage(
    string Id,
    string Title,
    RemoteDeckTile[] Tiles);

public sealed record RemoteDeckSnapshot(
    string ActiveProfileId,
    string ActiveProfileName,
    int Columns,
    int Rows,
    RemoteDeckPage[] Pages,
    string[] ProfileIds,
    string[] ProfileNames);

public static class StreamDeckPresets
{
    public static StreamDeckConfig CreateDefaultConfig() => new()
    {
        SchemaVersion = 1,
        ActiveProfileId = "media",
        Profiles =
        [
            CreateMediaControlProfile(),
            CreateEverydayPcProfile(),
            CreateBackThreadCompanionProfile()
        ]
    };

    public static StreamDeckProfile CreatePreset(string presetId) => presetId.ToLowerInvariant() switch
    {
        "media" => CreateMediaControlProfile(),
        "everyday" => CreateEverydayPcProfile(),
        "companion" => CreateBackThreadCompanionProfile(),
        _ => CreateMediaControlProfile()
    };

    public static StreamDeckProfile CreateMediaControlProfile() => new()
    {
        Id = "media",
        Name = "Media Control",
        Columns = 4,
        Rows = 3,
        Pages =
        [
            new StreamDeckPage
            {
                Id = "media-p1",
                Title = "Playback & Audio",
                Tiles =
                [
                    Tile("play-pause", 0, 0, "Play / Pause", "Media", "\uE768", "#2563EB", "media.toggle"),
                    Tile("prev-track", 0, 1, "Previous", "Media", "\uE892", "#475569", "media.previous"),
                    Tile("next-track", 0, 2, "Next Track", "Media", "\uE893", "#475569", "media.next"),
                    Tile("mute-audio", 0, 3, "Mute", "Audio", "\uE74F", "#DC2626", "audio.mute"),
                    Tile("vol-down", 1, 0, "Volume -", "Audio", "\uE993", "#0EA5E9", "audio.volume.down"),
                    Tile("vol-up", 1, 1, "Volume +", "Audio", "\uE995", "#0EA5E9", "audio.volume.up"),
                    Tile("mode-pc", 1, 2, "PC Only", "Output", "\uE7F4", "#334155", "audio.mode.set", new() { ["mode"] = "PcOnly" }),
                    Tile("mode-both", 1, 3, "PC + iPhone", "Output", "\uE767", "#16A34A", "audio.mode.set", new() { ["mode"] = "Both" }),
                    Tile("mode-phone", 2, 0, "iPhone Only", "Output", "\uE8EA", "#7C3AED", "audio.mode.set", new() { ["mode"] = "PhoneOnly" }),
                    Tile("sync-toggle", 2, 1, "Audio Sync", "Adaptive", "\uE895", "#0D9488", "audio.sync.toggle"),
                    Tile("return-win", 2, 2, "Return to PC", "Media", "\uE72B", "#D97706", "media.return"),
                    Tile("device-stat", 2, 3, "iPhone Status", "Device", "\uE8EA", "#4F46E5", "device.status")
                ]
            }
        ]
    };

    public static StreamDeckProfile CreateEverydayPcProfile() => new()
    {
        Id = "everyday",
        Name = "Everyday PC",
        Columns = 4,
        Rows = 3,
        Pages =
        [
            new StreamDeckPage
            {
                Id = "pc-p1",
                Title = "Productivity",
                Tiles =
                [
                    Tile("pc-play", 0, 0, "Play / Pause", "Media", "\uE768", "#2563EB", "media.toggle"),
                    Tile("pc-mute", 0, 1, "Mute", "Audio", "\uE74F", "#DC2626", "audio.mute"),
                    Tile("pc-voldown", 0, 2, "Volume -", "Audio", "\uE993", "#0EA5E9", "audio.volume.down"),
                    Tile("pc-volup", 0, 3, "Volume +", "Audio", "\uE995", "#0EA5E9", "audio.volume.up"),
                    Tile("pc-desktop", 1, 0, "Show Desktop", "Win+D", "\uE7F4", "#0284C7", "win.hotkey", new() { ["hotkey"] = "show_desktop" }),
                    Tile("pc-taskview", 1, 1, "Task View", "Win+Tab", "\uE7C4", "#6366F1", "win.hotkey", new() { ["hotkey"] = "task_view" }),
                    Tile("pc-snip", 1, 2, "Screenshot", "Win+Shift+S", "\uE722", "#8B5CF6", "win.hotkey", new() { ["hotkey"] = "screenshot_snip" }),
                    Tile("pc-dash", 1, 3, "Dashboard", "BackThread", "\uE80F", "#10B981", "app.open.page", new() { ["page"] = "overview" })
                ]
            }
        ]
    };

    public static StreamDeckProfile CreateBackThreadCompanionProfile() => new()
    {
        Id = "companion",
        Name = "BackThread Companion",
        Columns = 3,
        Rows = 3,
        Pages =
        [
            new StreamDeckPage
            {
                Id = "bt-p1",
                Title = "BackThread",
                Tiles =
                [
                    Tile("bt-over", 0, 0, "Overview", "Dashboard", "\uE80F", "#2563EB", "app.open.page", new() { ["page"] = "overview" }),
                    Tile("bt-dev", 0, 1, "Devices", "Pairing", "\uE8EA", "#4F46E5", "app.open.page", new() { ["page"] = "devices" }),
                    Tile("bt-aud", 0, 2, "Audio", "Routing", "\uE767", "#0EA5E9", "app.open.page", new() { ["page"] = "audio" }),
                    Tile("bt-notif", 1, 0, "Notifications", "Feed", "\uEA8F", "#D97706", "app.open.page", new() { ["page"] = "notifications" }),
                    Tile("bt-sync", 1, 1, "Audio Sync", "Toggle", "\uE895", "#0D9488", "audio.sync.toggle"),
                    Tile("bt-stat", 1, 2, "Connection", "Status", "\uE701", "#16A34A", "status.show"),
                    Tile("bt-play", 2, 0, "Play / Pause", "Media", "\uE768", "#334155", "media.toggle"),
                    Tile("bt-ret", 2, 1, "Return Media", "Windows", "\uE72B", "#7C3AED", "media.return"),
                    Tile("bt-phone", 2, 2, "iPhone Status", "Health", "\uE8EA", "#475569", "device.status")
                ]
            }
        ]
    };

    private static StreamDeckTile Tile(
        string id, int row, int col, string title, string subtitle, string glyph, string accentHex,
        string actionType, Dictionary<string, string>? parameters = null) => new()
    {
        Id = id,
        Row = row,
        Column = col,
        Title = title,
        Subtitle = subtitle,
        IconGlyph = glyph,
        AccentHex = accentHex,
        ActionType = actionType,
        Parameters = parameters ?? new(StringComparer.OrdinalIgnoreCase),
        Enabled = true
    };
}
