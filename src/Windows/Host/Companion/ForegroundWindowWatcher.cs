using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace BackThread.Host.Companion;

/// <summary>
/// Event-driven foreground window watcher on Windows (<c>SetWinEventHook(EVENT_SYSTEM_FOREGROUND)</c>)
/// used by Adaptive Context Surface to switch iPhone profiles automatically without polling.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ForegroundWindowWatcher : IDisposable
{
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WM_QUIT = 0x0012;

    private Thread? hookThread;
    private uint hookThreadId;
    private nint hookHandle;
    private volatile bool running;
    private volatile bool disposed;
    private string lastProcess = "";
    private string lastTitle = "";

    public event Action<string, string>? ForegroundChanged;
    public event Action<string>? Log;

    public (string ProcessName, string Title) Current
        => (Volatile.Read(ref lastProcess), Volatile.Read(ref lastTitle));

    public void Start()
    {
        if (disposed || running || !OperatingSystem.IsWindows())
            return;
        running = true;
        hookThread = new Thread(RunLoop)
        {
            IsBackground = true,
            Name = "BackThread.ForegroundWatcher"
        };
        hookThread.SetApartmentState(ApartmentState.STA);
        hookThread.Start();
    }

    public void Stop()
    {
        if (!running) return;
        running = false;
        uint tid = Volatile.Read(ref hookThreadId);
        if (tid != 0)
            PostThreadMessageW(tid, WM_QUIT, 0, 0);
        if (hookThread is { IsAlive: true } t && t != Thread.CurrentThread)
            t.Join(TimeSpan.FromSeconds(2));
        hookThread = null;
    }

    private void RunLoop()
    {
        hookThreadId = GetCurrentThreadId();
        WinEventProc proc = OnWinEvent;
        hookHandle = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, proc, 0, 0, WINEVENT_OUTOFCONTEXT);
        UpdateForegroundWindow(GetForegroundWindow());

        try
        {
            while (running && GetMessageW(out var msg, 0, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke("Foreground watcher warning: " + ex.Message);
        }
        finally
        {
            if (hookHandle != 0)
            {
                UnhookWinEvent(hookHandle);
                hookHandle = 0;
            }
            GC.KeepAlive(proc);
        }
    }

    private void OnWinEvent(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (eventType == EVENT_SYSTEM_FOREGROUND && hwnd != 0)
            UpdateForegroundWindow(hwnd);
    }

    private void UpdateForegroundWindow(nint hwnd)
    {
        if (hwnd == 0) return;
        string title = ReadWindowTitle(hwnd);
        string procName = ReadProcessName(hwnd);
        if (string.IsNullOrEmpty(procName) && string.IsNullOrEmpty(title))
            return;

        string prevProc = Volatile.Read(ref lastProcess);
        string prevTitle = Volatile.Read(ref lastTitle);
        if (string.Equals(prevProc, procName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(prevTitle, title, StringComparison.Ordinal))
            return;

        Volatile.Write(ref lastProcess, procName);
        Volatile.Write(ref lastTitle, title);
        ForegroundChanged?.Invoke(procName, title);
    }

    internal static string ReadWindowTitle(nint hwnd)
    {
        int len = GetWindowTextLengthW(hwnd);
        if (len <= 0) return "";
        var sb = new StringBuilder(Math.Min(len + 1, 512));
        _ = GetWindowTextW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    internal static string ReadProcessName(nint hwnd)
    {
        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return "";
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch (Exception)
        {
            return "";
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Stop();
    }

    private delegate void WinEventProc(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint hmodWinEventProc, WinEventProc lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(nint hWinEventHook);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(uint idThread, uint Msg, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
