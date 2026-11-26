using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace BackThread.Audio;

internal enum DataFlow { Render, Capture }
internal enum Role { Console, Multimedia, Communications }

internal sealed class ComApartment : IDisposable
{
    private readonly bool owns;
    public ComApartment()
    {
        int result = ComMethods.CoInitializeEx(0, 0);
        if (result != unchecked((int)0x80010106))
        {
            ComMethods.Check(result);
            owns = true;
        }
    }

    public void Dispose()
    {
        if (owns) ComMethods.CoUninitialize();
    }
}

internal sealed class ComReference<T>(T value) : IDisposable where T : class
{
    public T Value { get; } = value;
    public void Dispose() => ((ComObject)(object)Value).FinalRelease();
}

internal static unsafe partial class ComMethods
{
    private static readonly StrategyBasedComWrappers Wrappers = new();

    public static ComReference<T> Wrap<T>(nint pointer) where T : class
    {
        try { return new((T)Wrappers.GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.UniqueInstance)); }
        finally { Marshal.Release(pointer); }
    }

    public static ComReference<T> Service<T>(IAudioClient client) where T : class
    {
        Guid id = typeof(T).GUID;
        Check(client.GetService(in id, out nint native));
        return Wrap<T>(native);
    }

    public static void Check(int result)
    {
        if (result < 0) Marshal.ThrowExceptionForHR(result);
    }

    public static string TakeString(nint ptr)
    {
        try { return Marshal.PtrToStringUni(ptr) ?? ""; }
        finally { Marshal.FreeCoTaskMem(ptr); }
    }

    [LibraryImport("ole32.dll")] internal static partial int CoInitializeEx(nint reserved, uint apartment);
    [LibraryImport("ole32.dll")] internal static partial void CoUninitialize();
    [LibraryImport("ole32.dll")] internal static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);
    [LibraryImport("ole32.dll")] internal static partial int PropVariantClear(void* value);
}

internal sealed class MMDeviceEnumerator : IDisposable
{
    private static readonly Guid EnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private readonly ComApartment apartment;
    private readonly ComReference<IMMDeviceEnumerator> enumerator;

    public MMDeviceEnumerator()
    {
        apartment = new();
        try
        {
            Guid iid = typeof(IMMDeviceEnumerator).GUID;
            ComMethods.Check(ComMethods.CoCreateInstance(in EnumeratorClass, 0, 1, in iid, out nint native));
            enumerator = ComMethods.Wrap<IMMDeviceEnumerator>(native);
        }
        catch
        {
            apartment.Dispose();
            throw;
        }
    }

    public MMDevice GetDefaultAudioEndpoint(DataFlow flow, Role role)
    {
        ComMethods.Check(enumerator.Value.GetDefaultAudioEndpoint((int)flow, (int)role, out nint native));
        return new(ComMethods.Wrap<IMMDevice>(native));
    }

    public IDisposable NotifyRenderChange(DeviceChangeCallback callback) => new EndpointSubscription(enumerator.Value, callback);

    public void Dispose()
    {
        enumerator.Dispose();
        apartment.Dispose();
    }

    private sealed unsafe class EndpointSubscription : IDisposable
    {
        private readonly IMMDeviceEnumerator owner;
        private readonly DeviceChangeCallback callback;
        private readonly nint native;
        public EndpointSubscription(IMMDeviceEnumerator owner, DeviceChangeCallback callback)
        {
            this.owner = owner;
            this.callback = callback;
            native = (nint)ComInterfaceMarshaller<IMMNotificationClient>.ConvertToUnmanaged(callback);
            try { ComMethods.Check(owner.RegisterEndpointNotificationCallback(native)); }
            catch
            {
                ComInterfaceMarshaller<IMMNotificationClient>.Free((void*)native);
                throw;
            }
        }

        public void Dispose()
        {
            try { _ = owner.UnregisterEndpointNotificationCallback(native); }
            finally
            {
                ComInterfaceMarshaller<IMMNotificationClient>.Free((void*)native);
                GC.KeepAlive(callback);
            }
        }
    }
}

internal sealed class MMDevice(ComReference<IMMDevice> device) : IDisposable
{
    private EndpointVolume? volume;
    private AudioSessions? sessions;

    public ComReference<T> Activate<T>() where T : class
    {
        Guid id = typeof(T).GUID;
        ComMethods.Check(device.Value.Activate(in id, 1, 0, out nint native));
        return ComMethods.Wrap<T>(native);
    }

    public unsafe string FriendlyName
    {
        get
        {
            try
            {
                ComMethods.Check(device.Value.OpenPropertyStore(0, out nint native));
                using var properties = ComMethods.Wrap<IPropertyStore>(native);
                var name = new PropertyKey(new("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
                PropVariant value = default;
                try
                {
                    ComMethods.Check(properties.Value.GetValue(in name, &value));
                    return value.Type == 31 ? Marshal.PtrToStringUni(value.Data) ?? "Windows audio" : "Windows audio";
                }
                finally { _ = ComMethods.PropVariantClear(&value); }
            }
            catch (COMException) { return "Windows audio"; }
        }
    }

    public EndpointVolume AudioEndpointVolume => volume ??= new(Activate<IAudioEndpointVolume>());
    public AudioSessions AudioSessionManager => sessions ??= new(Activate<IAudioSessionManager2>());

    public void Dispose()
    {
        sessions?.Dispose();
        volume?.Dispose();
        device.Dispose();
    }
}
