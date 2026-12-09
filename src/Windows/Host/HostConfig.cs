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

public sealed record OmniPushConfig
{
    public bool Enabled { get; set; }
    /// <summary>builtin | external (empty infers external when ServerUrls is non-empty, otherwise builtin)</summary>
    public string Mode { get; set; } = "";
    public int BuiltInPort { get; set; } = 23454;
    public string[] ServerUrls { get; set; } = [];
    public string? CaDerBase64 { get; set; }
    public string? SpkiSha256Base64 { get; set; }
    public bool EnableSignals { get; set; }
    public int BatteryIntervalSec { get; set; } = 90;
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
    public int MaxPeerSessions { get; set; } = 8;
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
    public bool DeviceHasInternet { get; set; } = true;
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
    public OmniPushConfig OmniPush { get; set; } = new();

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
        string opMode = string.IsNullOrWhiteSpace(c.OmniPush.Mode) ? "builtin" : c.OmniPush.Mode.Trim().ToLowerInvariant();
        if (opMode is not ("builtin" or "external"))
            throw new InvalidDataException("omniPush.mode must be builtin or external");
        if (c.OmniPush.BuiltInPort != 0 && (c.OmniPush.BuiltInPort is < 1024 or > 65535 || c.OmniPush.BuiltInPort == c.ApiPort || c.OmniPush.BuiltInPort == c.DevicePort))
            throw new InvalidDataException("Invalid omniPush.builtInPort");
        if (c.OmniPush.BatteryIntervalSec is < 15 or > 600)
            throw new InvalidDataException("omniPush.batteryIntervalSec must be between 15 and 600");
        if (c.OmniPush.ServerUrls.Length > 8 || c.OmniPush.ServerUrls.Any(u => !IsValidHttpsOrigin(u)))
            throw new InvalidDataException("omniPush.serverUrls must contain up to 8 valid HTTPS origins");
        if (c.OmniPush.Enabled && opMode == "external" && c.OmniPush.ServerUrls.Length == 0)
            throw new InvalidDataException("omniPush.serverUrls requires at least 1 HTTPS origin when enabled in external mode");
        return c;
    }

    public static bool IsValidHttpsOrigin(string? url, bool allowLoopbackHttp = false)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        bool schemeOk = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || (allowLoopbackHttp && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && uri.IsLoopback);
        if (!schemeOk || string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;
        return string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/";
    }
}
