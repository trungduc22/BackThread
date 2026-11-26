using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace BackThread.Audio;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct PropertyKey(Guid Format, uint Property);

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct PropVariant
{
    [FieldOffset(0)] public ushort Type;
    [FieldOffset(8)] public nint Data;
}

[GeneratedComInterface, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
internal unsafe partial interface IPropertyStore
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int GetAt(uint index, out PropertyKey key);
    [PreserveSig] int GetValue(in PropertyKey key, PropVariant* value);
}

[GeneratedComInterface, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
internal partial interface IMMNotificationClient
{
    [PreserveSig] int OnDeviceStateChanged(nint id, uint state);
    [PreserveSig] int OnDeviceAdded(nint id);
    [PreserveSig] int OnDeviceRemoved(nint id);
    [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, nint id);
    [PreserveSig] int OnPropertyValueChanged(nint id, PropertyKey key);
}

[GeneratedComClass]
internal sealed partial class DeviceChangeCallback(Func<bool> signal) : IMMNotificationClient
{
    public int OnDeviceStateChanged(nint id, uint state) => 0;
    public int OnDeviceAdded(nint id) => 0;
    public int OnDeviceRemoved(nint id) => 0;
    public int OnDefaultDeviceChanged(int flow, int role, nint id)
    {
        if (flow == (int)DataFlow.Render && role == (int)Role.Multimedia)
            _ = signal();
        return 0;
    }
    public int OnPropertyValueChanged(nint id, PropertyKey key) => 0;
}

[GeneratedComInterface, Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
internal partial interface IAudioEndpointVolume
{
    [PreserveSig] int RegisterControlChangeNotify(nint callback);
    [PreserveSig] int UnregisterControlChangeNotify(nint callback);
    [PreserveSig] int GetChannelCount(out uint channels);
    [PreserveSig] int SetMasterVolumeLevel(float db, nint context);
    [PreserveSig] int SetMasterVolumeLevelScalar(float volume, nint context);
    [PreserveSig] int GetMasterVolumeLevel(out float db);
    [PreserveSig] int GetMasterVolumeLevelScalar(out float volume);
    [PreserveSig] int SetChannelVolumeLevel(uint channel, float db, nint context);
    [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float volume, nint context);
    [PreserveSig] int GetChannelVolumeLevel(uint channel, out float db);
    [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float volume);
    [PreserveSig] int SetMute(int mute, nint context);
    [PreserveSig] int GetMute(out int mute);
}

[GeneratedComInterface, Guid("657804FA-D6AD-4496-8A60-352752AF4F89")]
internal partial interface IAudioEndpointVolumeCallback
{
    [PreserveSig] int OnNotify(nint data);
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct EndpointVolumeData(Guid Context, int Muted, float MasterVolume);

internal sealed unsafe class EndpointVolume(ComReference<IAudioEndpointVolume> volume) : IDisposable
{
    private nint callbackPointer;
    private EndpointVolumeCallback? callback;
    public float MasterVolumeLevelScalar
    {
        get { ComMethods.Check(volume.Value.GetMasterVolumeLevelScalar(out float value)); return value; }
        set => ComMethods.Check(volume.Value.SetMasterVolumeLevelScalar(value, 0));
    }
    public bool Mute
    {
        get { ComMethods.Check(volume.Value.GetMute(out int value)); return value != 0; }
        set => ComMethods.Check(volume.Value.SetMute(value ? 1 : 0, 0));
    }

    public void Observe(Action<EndpointVolumeData> notify)
    {
        callback = new(notify);
        callbackPointer = (nint)ComInterfaceMarshaller<IAudioEndpointVolumeCallback>.ConvertToUnmanaged(callback);
        ComMethods.Check(volume.Value.RegisterControlChangeNotify(callbackPointer));
    }

    public void Dispose()
    {
        if (callbackPointer != 0)
        {
            _ = volume.Value.UnregisterControlChangeNotify(callbackPointer);
            ComInterfaceMarshaller<IAudioEndpointVolumeCallback>.Free((void*)callbackPointer);
            callbackPointer = 0;
        }
        volume.Dispose();
        GC.KeepAlive(callback);
    }
}

[GeneratedComClass]
internal sealed unsafe partial class EndpointVolumeCallback(Action<EndpointVolumeData> callback) : IAudioEndpointVolumeCallback
{
    public int OnNotify(nint data)
    {
        if (data != 0)
        {
            EndpointVolumeData value = *(EndpointVolumeData*)data;
            ThreadPool.QueueUserWorkItem(_ => callback(value));
        }
        return 0;
    }
}
