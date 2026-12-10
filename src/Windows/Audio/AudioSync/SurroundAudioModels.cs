namespace BackThread.Audio;

public sealed record SurroundAudioSourceInfo(
    string NodeId,
    string DisplayName,
    string DeviceKind,
    bool IsLocal,
    bool Online);

public sealed record SurroundSpeakerState(
    string NodeId,
    string DisplayName,
    string DeviceKind,
    string Route,
    string Role,
    double StageX,
    double StageY,
    double DelayOffsetMs,
    float Gain,
    bool Muted,
    bool Online,
    bool IsLocalPc,
    double EstimatedLatencyMs,
    double AppliedAdditionalDelayMs);

public sealed record SurroundSpeakerSavedConfig
{
    public string Role { get; set; } = "stereo";
    public double StageX { get; set; }
    public double StageY { get; set; }
    public double DelayOffsetMs { get; set; }
    public float Gain { get; set; } = 1.0f;
    public bool Muted { get; set; }
}

public sealed record SurroundConfig
{
    public bool Enabled { get; set; }
    public string Preset { get; set; } = "5.1";
    public string AudioSourceNodeId { get; set; } = "local";
    public Dictionary<string, SurroundSpeakerSavedConfig> Speakers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record SurroundStatusSnapshot(
    bool Enabled,
    string Preset,
    string AudioSourceNodeId,
    SurroundAudioSourceInfo[] AvailableSources,
    bool SweepActive,
    string? ActiveSweepNodeId,
    double TargetGroupLatencyMs,
    SurroundSpeakerState[] Speakers,
    DateTimeOffset UpdatedUtc);

public sealed record SurroundSetRequest(
    bool? Enabled = null,
    string? AudioSourceNodeId = null);

public sealed record SurroundSpeakerUpdateRequest(
    string NodeId,
    string? Role = null,
    double? StageX = null,
    double? StageY = null,
    double? DelayOffsetMs = null,
    float? Gain = null,
    bool? Muted = null);

public sealed record SurroundPresetRequest(string Preset);

public sealed record SurroundTestSweepRequest(string? NodeId = null);
