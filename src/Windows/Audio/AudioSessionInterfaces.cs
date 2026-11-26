using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace BackThread.Audio;

internal enum AudioSessionState { AudioSessionStateInactive, AudioSessionStateActive, AudioSessionStateExpired }

[GeneratedComInterface, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
internal partial interface IAudioSessionManager2
{
    [PreserveSig] int GetAudioSessionControl(nint session, uint flags, out nint control);
    [PreserveSig] int GetSimpleAudioVolume(nint session, uint flags, out nint volume);
    [PreserveSig] int GetSessionEnumerator(out nint enumerator);
}

[GeneratedComInterface, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
internal partial interface IAudioSessionEnumerator
{
    [PreserveSig] int GetCount(out int count);
    [PreserveSig] int GetSession(int index, out nint session);
}

[GeneratedComInterface, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
internal partial interface IAudioSessionControl2
{
    [PreserveSig] int GetState(out int state);
    [PreserveSig] int GetDisplayName(out nint text);
    [PreserveSig] int SetDisplayName(nint text, nint context);
    [PreserveSig] int GetIconPath(out nint text);
    [PreserveSig] int SetIconPath(nint text, nint context);
    [PreserveSig] int GetGroupingParam(out Guid group);
    [PreserveSig] int SetGroupingParam(in Guid group, nint context);
    [PreserveSig] int RegisterAudioSessionNotification(nint listener);
    [PreserveSig] int UnregisterAudioSessionNotification(nint listener);
    [PreserveSig] int GetSessionIdentifier(out nint id);
    [PreserveSig] int GetSessionInstanceIdentifier(out nint id);
    [PreserveSig] int GetProcessId(out uint pid);
}

[GeneratedComInterface, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
internal partial interface ISimpleAudioVolume
{
    [PreserveSig] int SetMasterVolume(float value, nint context);
    [PreserveSig] int GetMasterVolume(out float value);
    [PreserveSig] int SetMute(int value, nint context);
    [PreserveSig] int GetMute(out int value);
}

internal sealed class AudioSessions(ComReference<IAudioSessionManager2> manager) : IDisposable
{
    private ComReference<IAudioSessionEnumerator>? enumerator;
    private IAudioSessionEnumerator Enumerator
    {
        get
        {
            if (enumerator is null)
            {
                ComMethods.Check(manager.Value.GetSessionEnumerator(out nint address));
                enumerator = ComMethods.Wrap<IAudioSessionEnumerator>(address);
            }
            return enumerator.Value;
        }
    }

    public AudioSessions Sessions => this;
    public int Count
    {
        get { ComMethods.Check(Enumerator.GetCount(out int value)); return value; }
    }

    public AudioSession this[int index]
    {
        get
        {
            ComMethods.Check(Enumerator.GetSession(index, out nint address));
            return new(ComMethods.Wrap<IAudioSessionControl2>(address));
        }
    }

    public void Dispose()
    {
        enumerator?.Dispose();
        manager.Dispose();
    }
}

internal sealed class AudioSession(ComReference<IAudioSessionControl2> session) : IDisposable
{
    public AudioSessionState State
    {
        get { ComMethods.Check(session.Value.GetState(out int value)); return (AudioSessionState)value; }
    }
    public uint GetProcessID
    {
        get { ComMethods.Check(session.Value.GetProcessId(out uint value)); return value; }
    }
    public string DisplayName
    {
        get { ComMethods.Check(session.Value.GetDisplayName(out nint value)); return ComMethods.TakeString(value); }
    }
    public string? GetSessionIdentifier
    {
        get { ComMethods.Check(session.Value.GetSessionIdentifier(out nint value)); return ComMethods.TakeString(value); }
    }

    public AudioSession SimpleAudioVolume => this;
    public float Volume
    {
        get { ComMethods.Check(((ISimpleAudioVolume)session.Value).GetMasterVolume(out float value)); return value; }
        set => ComMethods.Check(((ISimpleAudioVolume)session.Value).SetMasterVolume(value, 0));
    }
    public bool Mute
    {
        get { ComMethods.Check(((ISimpleAudioVolume)session.Value).GetMute(out int value)); return value != 0; }
        set => ComMethods.Check(((ISimpleAudioVolume)session.Value).SetMute(value ? 1 : 0, 0));
    }

    public void Dispose() => session.Dispose();
}
