namespace BackThread.App.Services;

internal sealed class DeckConfigDto
{
    public int SchemaVersion { get; set; } = 1;
    public string ActiveProfileId { get; set; } = "media";
    public List<DeckProfileDto> Profiles { get; set; } = [];
}

internal sealed class DeckProfileDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int Columns { get; set; } = 4;
    public int Rows { get; set; } = 3;
    public List<DeckPageDto> Pages { get; set; } = [];
}

internal sealed class DeckPageDto
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public List<DeckTileDto> Tiles { get; set; } = [];
}

internal sealed class DeckTileDto
{
    public string Id { get; set; } = "";
    public int Row { get; set; }
    public int Column { get; set; }
    public string Title { get; set; } = "";
    public string? Subtitle { get; set; }
    public string IconGlyph { get; set; } = "\uE768";
    public string? AccentHex { get; set; }
    public string ActionType { get; set; } = "media.toggle";
    public Dictionary<string, string> Parameters { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Enabled { get; set; } = true;
}
