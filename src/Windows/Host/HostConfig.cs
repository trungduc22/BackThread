using System.Text.Json;
using BackThread.Media;
using BackThread.Transport;
using BackThread.Worker;

namespace BackThread.Host;

public sealed record AuthorizedAction(string Id, string Title, string Kind, string? Executable = null, string[]? Arguments = null);

public sealed record LanConfig
{
    public bool Enabled { get; set; } = true;
    public int Port { get; set; } = 23453;
    public string BindAddress { get; set; } = "0.0.0.0";
    public string? CertificatePath { get; set; }
    public string? DeviceRegistryPath { get; set; }
    public bool AdvertiseMdns { get; set; } = true;
    public bool AutoProvisionOverUsb { get; set; } = true;
}

public sealed record HostConfig
{
    public string KeyFile { get; set; } = "config/session.key";
    public string? SoundBubbleDirectory { get; init; }
    public string? SoundBubbleSignerSpkiBase64 { get; init; }
    public float SoundBubbleDucking { get; init; }
    public bool EnableAcousticGestures { get; init; }
    public string? AcousticGestureDirectory { get; init; }
    public string? AcousticGestureSignerSpkiBase64 { get; init; }
    public string? TrustedModuleKeyringPath { get; init; }
    public bool EnableWorldSenses { get; init; }
    public string? SenseDspDirectory { get; init; }
    public string? SenseDspSignerSpkiBase64 { get; init; }
    /// <summary>auto | usb | wifi | localhost</summary>
    public string Transport { get; set; } = "auto";
    public int MaxPeerSessions { get; set; } = 4;
    public int DevicePort { get; set; } = 23451;
    public string? DeviceSerial { get; set; }
    public int ApiPort { get; set; } = 23452;
    public bool EnableHttpApi { get; set; } = true;
    public bool EnableHiberDeskBridge { get; set; }
    public PowerProfile PowerProfile { get; set; } = PowerProfile.Balanced;
    public LanConfig Lan { get; set; } = new();
    public OffloadPolicyConfig Offload { get; set; } = new();
    public AutomationRuleConfig[] Rules { get; set; } = [];
    public ChargeGuardConfig ChargeGuard { get; set; } = new();
    public FeedProxyConfig FeedProxy { get; set; } = new();
    public DevMonitorConfig DevMonitor { get; set; } = new();
    public bool StreamAudio { get; set; } = true;
    public AudioOutputMode AudioOutputMode { get; set; } = AudioOutputMode.Both;
    public float AudioGain { get; set; } = 1;
    public bool FixtureAudio { get; set; }
    public bool DeviceHasInternet { get; set; }
    public bool HideSensitive { get; set; } = true;
    public bool CollectWindowsNotifications { get; set; }
    public bool AllowExperimentalYouTubeEmbed { get; set; }
    public string DefaultQualityCap { get; set; } = "auto";
    public bool KeepScreenAwakeDuringVideo { get; set; } = true;
    public bool PauseWindowsOnConfirmedHandoff { get; set; } = true;
    public bool PauseMediaOnCriticalNotification { get; set; }
    public string? SpotifyClientId { get; set; }
    public string SpotifyRedirectUri { get; set; } = "http://127.0.0.1:23452/v1/spotify/callback";
    public string? SpotifyTokenPath { get; set; }
    public string[] HighNotificationSources { get; set; } = [];
    public string[] CriticalNotificationSources { get; set; } = [];
    public string[] BlockedSources { get; set; } = [];
    public AuthorizedAction[] Actions { get; set; } = [new("media.toggle", "Play / Pause", "media.toggle")];

    public static HostConfig Load(string path)
    {
        var c = WireJson.Read<HostConfig>(File.ReadAllText(path)) ?? throw new InvalidDataException("Invalid configuration");
        if (c.Transport is not ("auto" or "usb" or "wifi" or "localhost") || c.DevicePort is < 1024 or > 65535 || c.ApiPort is < 1024 or > 65535 || c.ApiPort == c.DevicePort || c.Actions.Length > 32)
            throw new InvalidDataException("Invalid endpoint or actions");
        if (c.Lan.Port is < 1024 or > 65535 || c.Lan.Port == c.ApiPort || c.Lan.Port == c.DevicePort)
            throw new InvalidDataException("Invalid lan.port");
        if (!Enum.IsDefined(c.PowerProfile))
            throw new InvalidDataException("powerProfile must be Eco, Balanced, or Performance");
        if (!Enum.IsDefined(c.AudioOutputMode))
            throw new InvalidDataException("audioOutputMode must be PcOnly, PhoneOnly, or Both");
        if (!float.IsFinite(c.AudioGain) || c.AudioGain < 0 || c.AudioGain > 1)
            throw new InvalidDataException("audioGain must be between 0 and 1");
        if (c.DefaultQualityCap is not ("auto" or "720p" or "480p" or "audio-only"))
            throw new InvalidDataException("defaultQualityCap must be auto, 720p, 480p, or audio-only");
        if (c.Rules.Length > 64)
            throw new InvalidDataException("At most 64 automation rules are supported");
        return c;
    }
}
