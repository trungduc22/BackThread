using System.Runtime.InteropServices;

namespace BackThread.Audio;

/// <summary>Scoped multimedia timer request; released on every stream shutdown. No persistent OS setting.</summary>
internal sealed partial class AudioTimerScope : IDisposable
{
    [LibraryImport("winmm.dll")] private static partial uint timeBeginPeriod(uint milliseconds);
    [LibraryImport("winmm.dll")] private static partial uint timeEndPeriod(uint milliseconds);
    private readonly bool active = OperatingSystem.IsWindows() && timeBeginPeriod(1) == 0;
    public void Dispose() { if (active && OperatingSystem.IsWindows()) timeEndPeriod(1); }
}
