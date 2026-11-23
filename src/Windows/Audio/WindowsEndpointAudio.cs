using System.Runtime.CompilerServices;
using NAudio.CoreAudioApi;

namespace BackThread.Audio;

public sealed record EndpointVolumeSnapshot(
    bool Available,
    string? DeviceName,
    float VolumeScalar,
    bool Muted,
    bool MuteSavedByBackThread,
    string? Error = null);

public interface IMultimediaAudioController : IDisposable
{
    event EventHandler<EndpointVolumeSnapshot>? EndpointVolumeChanged;
    EndpointVolumeSnapshot GetState();
    EndpointVolumeSnapshot SetVolumeScalar(float scalar);
    EndpointVolumeSnapshot SetMuted(bool muted);
    EndpointVolumeSnapshot EnsureMutedForPhoneOnly();
    EndpointVolumeSnapshot RestoreMuteIfSaved();
    void StartObserving();
}

/// <summary>
/// Controls the active Windows default multimedia render endpoint volume and mute state
/// without changing the default output device. Preserves original mute state and always
/// restores it when leaving PhoneOnly mode, disconnecting, or disposing.
/// </summary>
public sealed class WindowsEndpointAudio : IMultimediaAudioController
{
    private readonly object gate = new();
    private bool muteSaved;
    private bool originalMuteState;
    private MMDeviceEnumerator? observerEnumerator;
    private MMDevice? observerDevice;
    private bool observing;

    public event EventHandler<EndpointVolumeSnapshot>? EndpointVolumeChanged;

    public void StartObserving()
    {
        lock (gate)
        {
            if (observing || !OperatingSystem.IsWindows())
                return;
            StartWindowsObserver();
        }
    }

    public EndpointVolumeSnapshot SetMuted(bool muted)
    {
        lock (gate)
        {
            if (!OperatingSystem.IsWindows())
                return new(false, null, 1f, muted, muteSaved, "Windows CoreAudio requires Windows");
            return WriteWindowsMute(muted, muteSaved);
        }
    }

    public EndpointVolumeSnapshot GetState()
    {
        lock (gate)
        {
            if (!OperatingSystem.IsWindows())
                return new(false, null, 1f, false, muteSaved, "Windows CoreAudio requires Windows");
            return ReadWindowsState(muteSaved);
        }
    }

    public EndpointVolumeSnapshot SetVolumeScalar(float scalar)
    {
        float clamped = Math.Clamp(float.IsFinite(scalar) ? scalar : 1f, 0f, 1f);
        lock (gate)
        {
            if (!OperatingSystem.IsWindows())
                return new(false, null, clamped, false, muteSaved, "Windows CoreAudio requires Windows");
            return WriteWindowsVolume(clamped, muteSaved);
        }
    }

    public EndpointVolumeSnapshot EnsureMutedForPhoneOnly()
    {
        lock (gate)
        {
            if (!OperatingSystem.IsWindows())
                return new(false, null, 1f, false, muteSaved, "Windows CoreAudio requires Windows");
            return MuteWindowsIfNeeded();
        }
    }

    public EndpointVolumeSnapshot RestoreMuteIfSaved()
    {
        lock (gate)
        {
            if (!muteSaved)
                return OperatingSystem.IsWindows()
                    ? ReadWindowsState(false)
                    : new(false, null, 1f, false, false, null);

            bool priorMute = originalMuteState;
            muteSaved = false;
            if (!OperatingSystem.IsWindows())
                return new(false, null, 1f, priorMute, false, null);

            return RestoreWindowsMute(priorMute);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static EndpointVolumeSnapshot ReadWindowsState(bool savedFlag)
    {
        try
        {
            using var devices = new MMDeviceEnumerator();
            using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return new(
                true,
                device.FriendlyName,
                Math.Clamp(device.AudioEndpointVolume.MasterVolumeLevelScalar, 0f, 1f),
                device.AudioEndpointVolume.Mute,
                savedFlag);
        }
        catch (Exception ex)
        {
            return new(false, null, 1f, false, savedFlag, ex.Message);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static EndpointVolumeSnapshot WriteWindowsVolume(float clamped, bool savedFlag)
    {
        try
        {
            using var devices = new MMDeviceEnumerator();
            using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            device.AudioEndpointVolume.MasterVolumeLevelScalar = clamped;
            return new(
                true,
                device.FriendlyName,
                Math.Clamp(device.AudioEndpointVolume.MasterVolumeLevelScalar, 0f, 1f),
                device.AudioEndpointVolume.Mute,
                savedFlag);
        }
        catch (Exception ex)
        {
            return new(false, null, clamped, false, savedFlag, ex.Message);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private EndpointVolumeSnapshot MuteWindowsIfNeeded()
    {
        try
        {
            using var devices = new MMDeviceEnumerator();
            using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (!muteSaved)
            {
                originalMuteState = device.AudioEndpointVolume.Mute;
                muteSaved = true;
            }
            if (!device.AudioEndpointVolume.Mute)
                device.AudioEndpointVolume.Mute = true;

            return new(
                true,
                device.FriendlyName,
                Math.Clamp(device.AudioEndpointVolume.MasterVolumeLevelScalar, 0f, 1f),
                device.AudioEndpointVolume.Mute,
                muteSaved);
        }
        catch (Exception ex)
        {
            return new(false, null, 1f, false, muteSaved, ex.Message);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static EndpointVolumeSnapshot RestoreWindowsMute(bool priorMute)
    {
        try
        {
            using var devices = new MMDeviceEnumerator();
            using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            device.AudioEndpointVolume.Mute = priorMute;
            return new(
                true,
                device.FriendlyName,
                Math.Clamp(device.AudioEndpointVolume.MasterVolumeLevelScalar, 0f, 1f),
                device.AudioEndpointVolume.Mute,
                false);
        }
        catch (Exception ex)
        {
            return new(false, null, 1f, priorMute, false, ex.Message);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void StartWindowsObserver()
    {
        try
        {
            observerEnumerator = new MMDeviceEnumerator();
            observerDevice = observerEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            observerDevice.AudioEndpointVolume.OnVolumeNotification += OnCoreAudioVolumeNotification;
            observing = true;
        }
        catch
        {
            StopWindowsObserver();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void StopWindowsObserver()
    {
        try
        {
            if (observerDevice is not null)
                observerDevice.AudioEndpointVolume.OnVolumeNotification -= OnCoreAudioVolumeNotification;
        }
        catch { }
        try { observerDevice?.Dispose(); } catch { }
        try { observerEnumerator?.Dispose(); } catch { }
        observerDevice = null;
        observerEnumerator = null;
        observing = false;
    }

    private void OnCoreAudioVolumeNotification(AudioVolumeNotificationData data)
    {
        bool saved;
        string? name;
        lock (gate)
        {
            saved = muteSaved;
            name = observerDevice?.FriendlyName;
        }
        var snap = new EndpointVolumeSnapshot(
            true,
            name,
            Math.Clamp(data.MasterVolume, 0f, 1f),
            data.Muted,
            saved);
        EndpointVolumeChanged?.Invoke(this, snap);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static EndpointVolumeSnapshot WriteWindowsMute(bool muted, bool savedFlag)
    {
        try
        {
            using var devices = new MMDeviceEnumerator();
            using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            device.AudioEndpointVolume.Mute = muted;
            return new(
                true,
                device.FriendlyName,
                Math.Clamp(device.AudioEndpointVolume.MasterVolumeLevelScalar, 0f, 1f),
                device.AudioEndpointVolume.Mute,
                savedFlag);
        }
        catch (Exception ex)
        {
            return new(false, null, 1f, muted, savedFlag, ex.Message);
        }
    }

    public void Dispose()
    {
        lock (gate) StopWindowsObserver();
        RestoreMuteIfSaved();
    }
}
