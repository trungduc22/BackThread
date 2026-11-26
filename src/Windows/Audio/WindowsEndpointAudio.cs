using System.Runtime.CompilerServices;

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
    private readonly ManualResetEvent stopObserver = new(false);
    private Thread? observerThread;

    public event EventHandler<EndpointVolumeSnapshot>? EndpointVolumeChanged;

    public void StartObserving()
    {
        lock (gate)
        {
            if (observerThread is not null || !OperatingSystem.IsWindows())
                return;
            observerThread = new Thread(ObserveWindowsEndpoint) { IsBackground = true, Name = "BackThread endpoint observer" };
            observerThread.Start();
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

    private void ObserveWindowsEndpoint()
    {
        using var changed = new AutoResetEvent(false);
        WaitHandle[] handles = [stopObserver, changed];
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var subscription = enumerator.NotifyRenderChange(new DeviceChangeCallback(changed.Set));
            do
            {
                try
                {
                    using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    string name = device.FriendlyName;
                    device.AudioEndpointVolume.Observe(data =>
                    {
                        bool saved;
                        lock (gate) saved = muteSaved;
                        EndpointVolumeChanged?.Invoke(this, new(true, name, Math.Clamp(data.MasterVolume, 0f, 1f),
                            data.Muted != 0, saved));
                    });
                    if (WaitHandle.WaitAny(handles) == 0) return;
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                    if (WaitHandle.WaitAny(handles, TimeSpan.FromSeconds(2)) == 0) return;
                }
            } while (true);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // The endpoint can be unavailable when running in a headless session.
        }
    }

    public static bool ToggleDefaultMicrophoneMute()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var mic = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
        bool muted = !mic.AudioEndpointVolume.Mute;
        mic.AudioEndpointVolume.Mute = muted;
        return muted;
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
        stopObserver.Set();
        observerThread?.Join();
        stopObserver.Dispose();
        RestoreMuteIfSaved();
    }
}
