using BackThread.Transport;

namespace BackThread.Audio;

/// <summary>
/// Manages Stage 3 Multi-Device Surround Sound configuration across up to 8 speaker nodes
/// (local PC, secondary Windows/macOS peers, and iPhones), 2D stage positions, ±50ms fine trims,
/// independent audio source selection, presets, and FL → C → FR → SR → SL → Sub sweep order.
/// </summary>
public sealed class SurroundAudioCoordinator
{
    public const string LocalSourceId = "local";
    public const string LocalSpeakerId = "windows-pc-local";
    public const double MinFineDelayMs = -50.0;
    public const double MaxFineDelayMs = 50.0;

    private sealed class LiveNode
    {
        public required string NodeId { get; init; }
        public required string DisplayName { get; set; }
        public required string DeviceKind { get; set; }
        public required string Route { get; set; }
        public required bool IsLocalPc { get; init; }
        public required bool CanBeAudioSource { get; init; }
        public bool Online { get; set; } = true;
    }

    private readonly object gate = new();
    private readonly string configPath;
    private readonly Dictionary<string, LiveNode> nodes = new(StringComparer.OrdinalIgnoreCase);
    private SurroundConfig config;
    private string? activeSweepNodeId;
    private bool sweepActive;

    public SurroundAudioCoordinator(string? configPath = null)
    {
        this.configPath = configPath ?? string.Empty;
        config = LoadConfig(this.configPath);
    }

    public bool IsEnabled { get { lock (gate) return config.Enabled; } }
    public string ActiveAudioSourceNodeId { get { lock (gate) return config.AudioSourceNodeId; } }

    public void RegisterOrUpdateSpeaker(
        string nodeId,
        string displayName,
        string deviceKind,
        string route,
        bool isLocalPc,
        bool canBeAudioSource,
        bool online = true)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return;
        lock (gate)
        {
            nodes[nodeId] = new LiveNode
            {
                NodeId = nodeId,
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? nodeId : displayName.Trim(),
                DeviceKind = string.IsNullOrWhiteSpace(deviceKind) ? "ios" : deviceKind.Trim().ToLowerInvariant(),
                Route = string.IsNullOrWhiteSpace(route) ? "Wi-Fi" : route.Trim(),
                IsLocalPc = isLocalPc,
                CanBeAudioSource = canBeAudioSource,
                Online = online
            };

            if (!config.Speakers.ContainsKey(nodeId))
            {
                var (x, y) = DefaultStagePosition(nodes.Count - 1);
                config.Speakers[nodeId] = new SurroundSpeakerSavedConfig
                {
                    Role = "stereo",
                    StageX = x,
                    StageY = y,
                    DelayOffsetMs = 0.0,
                    Gain = 1.0f,
                    Muted = false
                };
            }
        }
    }

    public void RemoveSpeaker(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return;
        lock (gate)
        {
            nodes.Remove(nodeId);
            if (string.Equals(config.AudioSourceNodeId, nodeId, StringComparison.OrdinalIgnoreCase))
            {
                config.AudioSourceNodeId = LocalSourceId;
                SaveConfigLocked();
            }
        }
    }

    public void SetEnabled(bool enabled)
    {
        lock (gate)
        {
            config.Enabled = enabled;
            SaveConfigLocked();
        }
    }

    public void SetAudioSource(string? sourceNodeId)
    {
        lock (gate)
        {
            string requested = string.IsNullOrWhiteSpace(sourceNodeId) ? LocalSourceId : sourceNodeId.Trim();
            if (!string.Equals(requested, LocalSourceId, StringComparison.OrdinalIgnoreCase) &&
                (!nodes.TryGetValue(requested, out var node) || !node.Online || !node.CanBeAudioSource))
            {
                requested = LocalSourceId;
            }
            config.AudioSourceNodeId = requested;
            SaveConfigLocked();
        }
    }

    public void UpdateSpeaker(SurroundSpeakerUpdateRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.NodeId)) return;
        lock (gate)
        {
            if (!config.Speakers.TryGetValue(req.NodeId, out var saved))
            {
                saved = new SurroundSpeakerSavedConfig();
                config.Speakers[req.NodeId] = saved;
            }
            if (req.Role is not null)
                saved.Role = SpatialSpeakerRoleExtensions.Parse(req.Role).ToWireName();
            if (req.StageX is double sx && double.IsFinite(sx))
                saved.StageX = Math.Round(Math.Clamp(sx, -1.0, 1.0), 3);
            if (req.StageY is double sy && double.IsFinite(sy))
                saved.StageY = Math.Round(Math.Clamp(sy, -1.0, 1.0), 3);
            if (req.DelayOffsetMs is double d && double.IsFinite(d))
                saved.DelayOffsetMs = Math.Round(Math.Clamp(d, MinFineDelayMs, MaxFineDelayMs), 1);
            if (req.Gain is float g && float.IsFinite(g))
                saved.Gain = MathF.Round(Math.Clamp(g, 0.0f, 1.5f), 2);
            if (req.Muted is bool m)
                saved.Muted = m;
            SaveConfigLocked();
        }
    }

    public void ApplyPreset(string? presetName)
    {
        string normalized = (presetName ?? "5.1").Trim().ToLowerInvariant() switch
        {
            "5.1" or "surround" => "5.1",
            "quad" or "4.0" => "quad",
            "stereo-pair" or "pair" => "stereo-pair",
            _ => "all-stereo"
        };

        lock (gate)
        {
            config.Preset = normalized;
            var ordered = nodes.Values
                .Where(n => n.Online)
                .OrderByDescending(n => n.IsLocalPc)
                .ThenByDescending(n => n.DeviceKind is "windows" or "macos")
                .ThenBy(n => n.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            (string Role, double X, double Y)[] layout = normalized switch
            {
                "5.1" =>
                [
                    ("fl", -0.70, -0.70),
                    ("fr",  0.70, -0.70),
                    ("center", 0.0, -0.82),
                    ("sl", -0.80,  0.65),
                    ("sr",  0.80,  0.65),
                    ("sub", 0.0,  -0.38)
                ],
                "quad" =>
                [
                    ("fl", -0.70, -0.70),
                    ("fr",  0.70, -0.70),
                    ("sl", -0.75,  0.70),
                    ("sr",  0.75,  0.70)
                ],
                "stereo-pair" =>
                [
                    ("fl", -0.70, -0.55),
                    ("fr",  0.70, -0.55)
                ],
                _ => []
            };

            for (int i = 0; i < ordered.Length; i++)
            {
                var node = ordered[i];
                if (!config.Speakers.TryGetValue(node.NodeId, out var saved))
                {
                    saved = new SurroundSpeakerSavedConfig();
                    config.Speakers[node.NodeId] = saved;
                }

                if (layout.Length == 0 || i >= layout.Length)
                {
                    var (x, y) = DefaultStagePosition(i);
                    saved.Role = "stereo";
                    saved.StageX = x;
                    saved.StageY = y;
                }
                else
                {
                    saved.Role = layout[i].Role;
                    saved.StageX = layout[i].X;
                    saved.StageY = layout[i].Y;
                }
            }
            SaveConfigLocked();
        }
    }

    public void SetSweepState(bool active, string? activeNodeId)
    {
        lock (gate)
        {
            sweepActive = active;
            activeSweepNodeId = active ? activeNodeId : null;
        }
    }

    public SurroundSpeakerState[] BuildSweepOrder(AudioSyncSnapshot? syncSnapshot = null)
    {
        var snap = GetSnapshot(syncSnapshot);
        return [.. snap.Speakers
            .Where(s => s.Online)
            .OrderBy(s => SweepRank(SpatialSpeakerRoleExtensions.Parse(s.Role)))
            .ThenBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)];
    }

    public SurroundSpeakerState? GetSpeaker(string nodeId, AudioSyncSnapshot? syncSnapshot = null)
        => GetSnapshot(syncSnapshot).Speakers.FirstOrDefault(s => string.Equals(s.NodeId, nodeId, StringComparison.OrdinalIgnoreCase));

    public SurroundStatusSnapshot GetSnapshot(AudioSyncSnapshot? syncSnapshot = null)
    {
        lock (gate)
        {
            var telemetryById = syncSnapshot?.Devices.ToDictionary(d => d.DeviceId, StringComparer.OrdinalIgnoreCase)
                ?? new Dictionary<string, SyncDeviceTelemetry>(StringComparer.OrdinalIgnoreCase);

            var sources = new List<SurroundAudioSourceInfo>
            {
                new(LocalSourceId, "Windows PC (này)", "windows", IsLocal: true, Online: true)
            };
            foreach (var n in nodes.Values.Where(n => n.Online && !n.IsLocalPc && n.CanBeAudioSource).OrderBy(n => n.DisplayName, StringComparer.OrdinalIgnoreCase))
            {
                sources.Add(new SurroundAudioSourceInfo(n.NodeId, n.DisplayName, n.DeviceKind, IsLocal: false, Online: n.Online));
            }

            if (!string.Equals(config.AudioSourceNodeId, LocalSourceId, StringComparison.OrdinalIgnoreCase) &&
                !sources.Any(s => string.Equals(s.NodeId, config.AudioSourceNodeId, StringComparison.OrdinalIgnoreCase)))
            {
                config.AudioSourceNodeId = LocalSourceId;
            }

            var speakerStates = new List<SurroundSpeakerState>(nodes.Count);
            foreach (var n in nodes.Values.OrderByDescending(x => x.IsLocalPc).ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase))
            {
                config.Speakers.TryGetValue(n.NodeId, out var saved);
                saved ??= new SurroundSpeakerSavedConfig();
                telemetryById.TryGetValue(n.NodeId, out var tele);

                speakerStates.Add(new SurroundSpeakerState(
                    NodeId: n.NodeId,
                    DisplayName: n.DisplayName,
                    DeviceKind: n.DeviceKind,
                    Route: n.Route,
                    Role: SpatialSpeakerRoleExtensions.Parse(saved.Role).ToWireName(),
                    StageX: saved.StageX,
                    StageY: saved.StageY,
                    DelayOffsetMs: saved.DelayOffsetMs,
                    Gain: saved.Gain,
                    Muted: saved.Muted,
                    Online: n.Online,
                    IsLocalPc: n.IsLocalPc,
                    EstimatedLatencyMs: tele?.EstimatedOutputLatencyMs ?? (n.IsLocalPc ? 24.0 : 45.0),
                    AppliedAdditionalDelayMs: tele?.AppliedAdditionalDelayMs ?? 0.0));
            }

            return new SurroundStatusSnapshot(
                Enabled: config.Enabled,
                Preset: config.Preset,
                AudioSourceNodeId: config.AudioSourceNodeId,
                AvailableSources: [.. sources],
                SweepActive: sweepActive,
                ActiveSweepNodeId: activeSweepNodeId,
                TargetGroupLatencyMs: syncSnapshot?.TargetGroupLatencyMs ?? 0.0,
                Speakers: [.. speakerStates],
                UpdatedUtc: DateTimeOffset.UtcNow);
        }
    }

    private static int SweepRank(SpatialSpeakerRole role) => role switch
    {
        SpatialSpeakerRole.FrontLeft => 0,
        SpatialSpeakerRole.Center => 1,
        SpatialSpeakerRole.FrontRight => 2,
        SpatialSpeakerRole.SurroundRight => 3,
        SpatialSpeakerRole.SurroundLeft => 4,
        SpatialSpeakerRole.Subwoofer => 5,
        SpatialSpeakerRole.Stereo => 6,
        SpatialSpeakerRole.Mono => 7,
        _ => 8
    };

    private static (double X, double Y) DefaultStagePosition(int index) => (index % 6) switch
    {
        0 => (-0.65, -0.65),
        1 => (0.65, -0.65),
        2 => (0.0, -0.80),
        3 => (-0.75, 0.60),
        4 => (0.75, 0.60),
        _ => (0.0, 0.75)
    };

    private static SurroundConfig LoadConfig(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new SurroundConfig();
        try
        {
            if (File.Exists(path))
                return WireJson.Read<SurroundConfig>(File.ReadAllText(path)) ?? new SurroundConfig();
        }
        catch { }
        return new SurroundConfig();
    }

    private void SaveConfigLocked()
    {
        if (string.IsNullOrWhiteSpace(configPath))
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            string tmp = configPath + ".tmp";
            File.WriteAllText(tmp, WireJson.String(config));
            File.Move(tmp, configPath, overwrite: true);
        }
        catch { }
    }
}
