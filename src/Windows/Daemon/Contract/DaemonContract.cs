using NativeShellKit.Abstractions.Identity;
using LopitanCore.Abstractions;

namespace BackThread.Desktop;

/// <summary>
/// Shared Daemon ⇄ Dashboard contract. This file is compiled into BOTH BackThread.Daemon and
/// BackThread.App (linked source) so the AppIdentity, IPC pipe, DPAPI HMAC key, and allowlisted
/// operation names can never drift between the two processes.
/// </summary>
public static class DaemonContract
{
    public const string AppId = "backthread";
    public const string DisplayName = "BackThread";
    public const string Publisher = "trungduc22";
    public const string Version = "0.10.0";

    public const string DaemonMutexName = @"Local\BackThread_Daemon_v1";
    public const string DaemonActivationPipe = "BackThread_Daemon_Act_v1";
    public const string AppMutexName = @"Local\BackThread_App_v1";
    public const string AppActivationPipe = "BackThread_App_Act_v1";

    public const string DaemonExecutableName = "BackThread.Daemon.exe";
    public const string AppExecutableName = "BackThread.App.exe";

    /// <summary>Optional override for locating the sibling executable when the two apps are not co-located.</summary>
    public const string DaemonPathEnvironmentVariable = "BACKTHREAD_DAEMON_PATH";
    public const string AppPathEnvironmentVariable = "BACKTHREAD_APP_PATH";

    public static AppIdentity CreateIdentity(string? baseDataRoot = null) =>
        new(AppId, DisplayName, Publisher, Version, baseDataRoot);

    /// <summary>Resolves a sibling executable (same folder first, then the environment override).</summary>
    public static string? ResolveSibling(string executableName, string environmentVariable)
    {
        string local = Path.Combine(AppContext.BaseDirectory, executableName);
        if (File.Exists(local))
            return local;
        string? overridePath = Environment.GetEnvironmentVariable(environmentVariable);
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath)
            && overridePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return Path.GetFullPath(overridePath);
        return null;
    }
}

/// <summary>Explicit Named Pipe operation allowlist (AGENTS.md: never expose arbitrary command execution).</summary>
public static class DaemonOperations
{
    public const string StatusGet = "status.get";
    public const string TelemetryGet = "telemetry.get";
    public const string LanStatus = "lan.status";
    public const string LanPairStart = "lan.pair.start";
    public const string LanDevicesList = "lan.devices.list";
    public const string LanDevicesRevoke = "lan.devices.revoke";
    public const string LanDevicesRemove = "lan.devices.remove";
    public const string PeersList = "peers.list";
    public const string PeersSelect = "peers.select";
    public const string PeersAudioGainSet = "peers.audio.gain.set";
    public const string PeersAudioMuteSet = "peers.audio.mute.set";
    public const string PeersLeaseStatus = "peers.lease.status";
    public const string DeckState = "deck.state";
    public const string DeckSave = "deck.save";
    public const string DeckInvoke = "deck.invoke";
    public const string DeckProfileSet = "deck.profile.set";
    public const string DeckPresetApply = "deck.preset.apply";
    public const string AudioState = "audio.state";
    public const string AudioModeSet = "audio.mode.set";
    public const string AudioVolumeSet = "audio.volume.set";
    public const string AudioMixerList = "audio.mixer.list";
    public const string AudioMixerSet = "audio.mixer.set";
    public const string AudioSyncStatus = "audio.sync.status";
    public const string AudioSyncSet = "audio.sync.set";
    public const string AudioSyncCalibrate = "audio.sync.calibrate";
    public const string AudioSyncBeep = "audio.sync.beep";
    public const string AudioSurroundStatus = "audio.surround.status";
    public const string AudioSurroundSet = "audio.surround.set";
    public const string AudioSurroundSpeakerSet = "audio.surround.speaker.set";
    public const string AudioSurroundPresetApply = "audio.surround.preset.apply";
    public const string AudioSurroundTestSweep = "audio.surround.test.sweep";
    public const string MediaStatus = "media.status";
    public const string MediaSubmit = "media.submit";
    public const string MediaCommand = "media.command";
    public const string MediaReturn = "media.return";
    public const string OffloadStatus = "offload.status";
    public const string OffloadEvaluate = "offload.evaluate";
    public const string PowerProfileSet = "power.profile.set";
    public const string GpuSample = "gpu.sample";
    public const string ProcessesSample = "processes.sample";
    public const string DevSample = "dev.sample";
    public const string RulesStatus = "rules.status";
    public const string RulesPause = "rules.pause";
    public const string ChargeGuardStatus = "chargeguard.status";
    public const string NotificationsStatus = "notifications.status";
    public const string OmniPushStatus = "omnipush.status";
    public const string OmniPushSave = "omnipush.save";
    public const string OmniPushTest = "omnipush.test";
    public const string DiagnosticsSnapshot = "diagnostics.snapshot";
    public const string LogsTail = "logs.tail";
    public const string DaemonShutdown = "daemon.shutdown";
    public const string LiveActivityQuery = "live.activity.query";
    public const string CompatibilityProbe = "compat.probe";
    public const string MeshStatus = "mesh.status";
    public const string MeshRoleSet = "mesh.role.set";
    public const string MeshPairMaster = "mesh.pair.master";
    public const string MeshLayoutSet = "mesh.layout.set";
    public const string MeshKvmSettingsSet = "mesh.kvm.settings.set";
    public const string MeshKvmRelease = "mesh.kvm.release";
    public const string MeshTransferCancel = "mesh.transfer.cancel";
    public const string MeshClipboardStatus = "mesh.clipboard.status";
    public const string MeshClipboardSet = "mesh.clipboard.set";
    public const string MeshClipboardPush = "mesh.clipboard.push";
    public const string CompanionStatus = "companion.status";
    public const string CompanionAssign = "companion.assign";
    public const string CompanionWindowsList = "companion.windows.list";
    public const string CompanionCameraRequest = "companion.camera.request";
    public const string CompanionSurfacePush = "companion.surface.push";
    public const string CompanionTestPush = "companion.test.push";
    public const string CompanionPrioritySet = "companion.priority.set";
    public const string CompanionPinSet = "companion.pin.set";
    public const string CronStatus = "cron.status";
    public const string CronJobUpsert = "cron.job.upsert";
    public const string CronJobDelete = "cron.job.delete";
    public const string CronSync = "cron.sync";
    public const string CronRunNow = "cron.run_now";
    public const string CronLogsFetch = "cron.logs.fetch";
    public const string CronAlertsDrain = "cron.alerts.drain";

    public static readonly IReadOnlyList<string> All =
    (string[])[
        StatusGet, TelemetryGet, LanStatus, LanPairStart, LanDevicesList, LanDevicesRevoke, LanDevicesRemove,
        PeersList, PeersSelect, PeersAudioGainSet, PeersAudioMuteSet, PeersLeaseStatus,
        DeckState, DeckSave, DeckInvoke, DeckProfileSet, DeckPresetApply,
        AudioState, AudioModeSet, AudioVolumeSet, AudioMixerList, AudioMixerSet,
        AudioSyncStatus, AudioSyncSet, AudioSyncCalibrate, AudioSyncBeep,
        AudioSurroundStatus, AudioSurroundSet, AudioSurroundSpeakerSet, AudioSurroundPresetApply, AudioSurroundTestSweep,
        MediaStatus, MediaSubmit, MediaCommand, MediaReturn,
        OffloadStatus, OffloadEvaluate, PowerProfileSet,
        GpuSample, ProcessesSample, DevSample,
        RulesStatus, RulesPause, ChargeGuardStatus, NotificationsStatus,
        OmniPushStatus, OmniPushSave, OmniPushTest,
        DiagnosticsSnapshot, LogsTail, DaemonShutdown, LiveActivityQuery, CompatibilityProbe,
        MeshStatus, MeshRoleSet, MeshPairMaster, MeshLayoutSet, MeshKvmSettingsSet, MeshKvmRelease, MeshTransferCancel,
        MeshClipboardStatus, MeshClipboardSet, MeshClipboardPush,
        CompanionStatus, CompanionAssign, CompanionWindowsList, CompanionCameraRequest, CompanionSurfacePush, CompanionTestPush, CompanionPrioritySet, CompanionPinSet,
        CronStatus, CronJobUpsert, CronJobDelete, CronSync, CronRunNow, CronLogsFetch, CronAlertsDrain,
        InterAppOperations.SenseSnapshotQuery, InterAppOperations.SenseCapabilitiesQuery, InterAppOperations.GestureSnapshotQuery
    ];

    /// <summary>Media transport commands the dashboard may forward (no free-form strings reach the router).</summary>
    public static readonly IReadOnlyList<string> AllowedMediaCommands = (string[])["toggle", "play", "pause", "next", "previous", "seek"];
}
