using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using BackThread.Transport;

namespace BackThread.Host.Mesh;

/// <summary>
/// Native AOT-safe Windows KVM capture (<c>WH_MOUSE_LL</c> / <c>WH_KEYBOARD_LL</c> + <c>ClipCursor</c>)
/// and injection (<c>SendInput</c>) backend with fail-safe release hotkey and 500ms disconnect watchdog.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsKvmBackend : IDisposable
{
    private const nuint BackThreadInjectTag = 0x42544B56u; // "BTKV"
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;

    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP = 0x0101;
    private const uint WM_SYSKEYDOWN = 0x0104;
    private const uint WM_SYSKEYUP = 0x0105;

    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_MBUTTONDOWN = 0x0207;
    private const uint WM_MBUTTONUP = 0x0208;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_XBUTTONDOWN = 0x020B;
    private const uint WM_XBUTTONUP = 0x020C;
    private const uint WM_MOUSEHWHEEL = 0x020E;

    private const uint WM_QUIT = 0x0012;
    private const int VK_LBUTTON = 0x01;
    private const ushort VK_ESCAPE = 0x1B;
    private const uint VK_PACKET = 0xE7;
    private const uint LLKHF_EXTENDED = 0x01;
    private const uint LLKHF_INJECTED = 0x10;
    private const uint LLMHF_INJECTED = 0x01;

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_XDOWN = 0x0080;
    private const uint MOUSEEVENTF_XUP = 0x0100;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x01000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;
    private const uint KEYEVENTF_SCANCODE = 0x0008;

    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private const uint MONITOR_DEFAULTTONEAREST = 2;

    private static WindowsKvmBackend? activeInstance;

    private readonly MeshLayoutEngine layout;
    private readonly string localNodeId;
    private readonly EdgeDwellTracker dwell = new();
    private readonly FailsafeHotkeyDetector failsafe = new();
    private readonly KvmInputWatchdog watchdog = new();
    private readonly Lock stateGate = new();
    private readonly Lock dwellGate = new();

    private Thread? hookThread;
    private uint hookThreadId;
    private nint mouseHook;
    private nint keyboardHook;
    private Timer? watchdogTimer;
    private volatile bool running;
    private volatile bool disposed;

    private volatile bool capturingForRemote;
    private long enterCaptureTickMs;
    private long exitCaptureCooldownUntilTickMs;
    private int metricsPollCounter;
    private ScreenMetricsSnapshot? lastObservedMetrics;
    private string? activeTargetNodeId;
    private bool swapCtrlCmdForTarget;
    private int parkX = 500;
    private int parkY = 500;
    private int edgeDwellMs = 40;
    private int cornerDeadZonePx = 24;
    private bool allowCornerCrossing;
    private double scrollSensitivity = 1.0;
    private bool quickJumpHotkeyEnabled = true;
    private InputModifiers localModifiers;

    private static readonly Lock monitorEnumGate = new();
    private static readonly List<MonitorDisplayRect> enumeratedMonitors = [];

    // Track remote controller info when this Windows PC is the target.
    private string? remoteControllerNodeId;
    private ScreenEdge? returnEdge;

    public event Action<EdgeCrossingDecision>? EdgeCrossed;
    public event Action<InputEvent, string?>? CapturedInput;
    public event Action? FailsafeReleased;
    public event Action<ScreenEdge, int>? ReturnEdgeHit;
    public event Action<ScreenMetricsSnapshot>? ScreenMetricsChanged;
    public event Action? QuickJumpHotkeyPressed;
    public event Action<string>? Log;

    private volatile bool edgeDwellEnabled = true;

    public bool IsCapturingRemote => capturingForRemote;
    public bool IsBeingControlledRemotely => watchdog.IsActive;
    internal static int NativeInputStructSize => Unsafe.SizeOf<INPUT>();
    public string? ActiveTargetNodeId
    {
        get { lock (stateGate) return activeTargetNodeId; }
    }

    internal static bool IsLeftMouseButtonDown()
        => OperatingSystem.IsWindows() && (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;

    internal static void InjectTaggedLeftMouseDown()
    {
        if (OperatingSystem.IsWindows())
            SendMouseInput(0, 0, 0, MOUSEEVENTF_LEFTDOWN);
    }

    public WindowsKvmBackend(MeshLayoutEngine layout, string localNodeId)
    {
        this.layout = layout;
        this.localNodeId = localNodeId;
    }

    public static ScreenMetricsSnapshot ReadLocalScreenMetrics()
    {
        if (!OperatingSystem.IsWindows())
            return new ScreenMetricsSnapshot(1920, 1080, 1.0, 0, 0);

        var monitors = EnumeratePhysicalMonitors();
        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (vw > 0 && vh > 0)
        {
            int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
            return new ScreenMetricsSnapshot(vw, vh, 1.0, vx, vy, monitors);
        }

        int w = GetSystemMetrics(SM_CXSCREEN);
        int h = GetSystemMetrics(SM_CYSCREEN);
        if (w <= 0) w = 1920;
        if (h <= 0) h = 1080;
        return new ScreenMetricsSnapshot(w, h, 1.0, 0, 0, monitors);
    }

    private static unsafe MonitorDisplayRect[] EnumeratePhysicalMonitors()
    {
        lock (monitorEnumGate)
        {
            enumeratedMonitors.Clear();
            delegate* unmanaged[Stdcall]<nint, nint, RECT*, nint, int> cb = &MonitorEnumCallback;
            _ = EnumDisplayMonitors(nint.Zero, nint.Zero, (nint)cb, nint.Zero);
            if (enumeratedMonitors.Count == 0)
                return [];

            var ordered = enumeratedMonitors
                .OrderByDescending(m => m.IsPrimary)
                .ThenBy(m => m.X)
                .ThenBy(m => m.Y)
                .ToArray();
            for (int i = 0; i < ordered.Length; i++)
            {
                var m = ordered[i];
                ordered[i] = m with
                {
                    Index = i + 1,
                    Name = m.IsPrimary ? $"Màn {i + 1} (Chính)" : $"Màn {i + 1}"
                };
            }
            return ordered;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int MonitorEnumCallback(nint hMonitor, nint hdcMonitor, RECT* lprcMonitor, nint dwData)
    {
        var info = new MONITORINFO { CbSize = (uint)sizeof(MONITORINFO) };
        if (GetMonitorInfoW(hMonitor, ref info))
        {
            int w = Math.Max(1, info.RcMonitor.Right - info.RcMonitor.Left);
            int h = Math.Max(1, info.RcMonitor.Bottom - info.RcMonitor.Top);
            bool primary = (info.DwFlags & 1u) != 0;
            enumeratedMonitors.Add(new MonitorDisplayRect(0, "", info.RcMonitor.Left, info.RcMonitor.Top, w, h, primary));
        }
        return 1;
    }

    private static bool ScreenMetricsEqual(ScreenMetricsSnapshot a, ScreenMetricsSnapshot b)
    {
        if (a.Width != b.Width || a.Height != b.Height || a.OriginX != b.OriginX || a.OriginY != b.OriginY)
            return false;
        var ma = a.Monitors ?? [];
        var mb = b.Monitors ?? [];
        return ma.AsSpan().SequenceEqual(mb);
    }

    private static (int X, int Y) ReadPrimaryMonitorCenter()
    {
        if (!OperatingSystem.IsWindows())
            return (640, 360);
        int pw = GetSystemMetrics(SM_CXSCREEN);
        int ph = GetSystemMetrics(SM_CYSCREEN);
        if (pw <= 0) pw = 1280;
        if (ph <= 0) ph = 720;
        return (Math.Max(10, pw / 2), Math.Max(10, ph / 2));
    }

    private static unsafe (int X, int Y) ClampPointToNearestMonitor(int x, int y)
    {
        if (!OperatingSystem.IsWindows())
            return (x, y);
        nint hMon = MonitorFromPoint(new POINT { X = x, Y = y }, MONITOR_DEFAULTTONEAREST);
        if (hMon == nint.Zero)
            return (x, y);
        var info = new MONITORINFO { CbSize = (uint)sizeof(MONITORINFO) };
        if (!GetMonitorInfoW(hMon, ref info))
            return (x, y);
        int minX = info.RcMonitor.Left + 8;
        int maxX = Math.Max(minX, info.RcMonitor.Right - 9);
        int minY = info.RcMonitor.Top + 8;
        int maxY = Math.Max(minY, info.RcMonitor.Bottom - 9);
        return (Math.Clamp(x, minX, maxX), Math.Clamp(y, minY, maxY));
    }

    public void SetEdgeDwellActive(bool enabled)
    {
        edgeDwellEnabled = enabled;
        if (!enabled)
        {
            lock (dwellGate) dwell.Reset();
        }
    }

    public void UpdateSettings(
        int dwellMs,
        int deadZonePx,
        bool allowCornerCrossing = false,
        double scrollSensitivity = 1.0,
        bool quickJumpHotkeyEnabled = true)
    {
        edgeDwellMs = Math.Clamp(dwellMs, 0, 1000);
        cornerDeadZonePx = Math.Clamp(deadZonePx, 0, 200);
        this.allowCornerCrossing = allowCornerCrossing;
        this.scrollSensitivity = Math.Clamp(scrollSensitivity, 0.5, 3.0);
        this.quickJumpHotkeyEnabled = quickJumpHotkeyEnabled;
    }

    public void Start()
    {
        if (disposed || running || !OperatingSystem.IsWindows()) return;
        try { _ = SetProcessDpiAwarenessContext((nint)(-4)); } catch { }
        running = true;
        Volatile.Write(ref activeInstance, this);

        watchdogTimer = new Timer(_ =>
        {
            PollWatchdog();
            PollEdgeDwell();
        }, null, 30, 30);
        hookThread = new Thread(RunHookLoop)
        {
            IsBackground = true,
            Name = "BackThread.KvmHooks"
        };
        hookThread.SetApartmentState(ApartmentState.STA);
        hookThread.Start();
    }

    public void Stop()
    {
        if (!running) return;
        running = false;
        ExitRemoteCapture(warpPoint: null);
        ForceReleaseAllInjected();

        watchdogTimer?.Dispose();
        watchdogTimer = null;

        uint tid = Volatile.Read(ref hookThreadId);
        if (tid != 0)
            PostThreadMessageW(tid, WM_QUIT, 0, 0);

        if (hookThread is { IsAlive: true } t && t != Thread.CurrentThread)
            t.Join(TimeSpan.FromSeconds(2));

        hookThread = null;
        if (ReferenceEquals(Volatile.Read(ref activeInstance), this))
            Volatile.Write(ref activeInstance, null);
    }

    public bool EnterRemoteCapture(string targetNodeId, bool swapCtrlCmd, bool cancelLocalDrag = false)
    {
        var (cx, cy) = ReadPrimaryMonitorCenter();
        bool leftHeld = IsLeftMouseButtonDown();
        Volatile.Write(ref enterCaptureTickMs, Environment.TickCount64);
        lock (dwellGate) dwell.Reset();
        lock (stateGate)
        {
            activeTargetNodeId = targetNodeId;
            swapCtrlCmdForTarget = swapCtrlCmd;
            parkX = cx;
            parkY = cy;
            localModifiers = InputModifiers.None;
            failsafe.Reset();
            capturingForRemote = true;
        }

        if (OperatingSystem.IsWindows())
        {
            if (cancelLocalDrag)
            {
                // Cancel Explorer's local drag modal loop cleanly (Copy semantics: source untouched)
                // before moving the local cursor to the center park position.
                InjectRawVirtualKey(VK_ESCAPE, extended: false, down: true);
                InjectRawVirtualKey(VK_ESCAPE, extended: false, down: false);
            }

            SetCursorPos(parkX, parkY);
        }

        return leftHeld;
    }

    public void ExitRemoteCapture((int X, int Y)? warpPoint)
    {
        bool wasCapturing;
        Volatile.Write(ref exitCaptureCooldownUntilTickMs, Environment.TickCount64 + 350);
        lock (dwellGate) dwell.Reset();
        lock (stateGate)
        {
            wasCapturing = capturingForRemote;
            capturingForRemote = false;
            activeTargetNodeId = null;
            localModifiers = InputModifiers.None;
        }

        if (OperatingSystem.IsWindows())
        {
            ClipCursorNull(nint.Zero);
            if (wasCapturing && warpPoint is { } pt)
            {
                var safePt = ClampPointToNearestMonitor(pt.X, pt.Y);
                SetCursorPos(safePt.X, safePt.Y);
            }
        }
    }

    public void BeginRemoteTargetSession(string controllerNodeId, ScreenEdge entryEdge, int normalizedCoord)
    {
        var metrics = ReadLocalScreenMetrics();
        var (tx, ty) = MeshLayoutEngine.MapEntryPoint(entryEdge, normalizedCoord, metrics.Width, metrics.Height, inset: 28);
        var safePt = ClampPointToNearestMonitor(metrics.OriginX + tx, metrics.OriginY + ty);
        lock (stateGate)
        {
            remoteControllerNodeId = controllerNodeId;
            returnEdge = entryEdge;
        }
        watchdog.RecordActivity(Environment.TickCount64);
        if (OperatingSystem.IsWindows())
            SetCursorPos(safePt.X, safePt.Y);
    }

    public void InjectInputEvent(in InputEvent ev, string? unicodeText)
    {
        if (!OperatingSystem.IsWindows() || disposed) return;
        long now = Environment.TickCount64;

        switch (ev.Kind)
        {
            case InputEventKind.Heartbeat:
                watchdog.RecordActivity(now);
                break;

            case InputEventKind.ReleaseAll:
                ForceReleaseAllInjected();
                break;

            case InputEventKind.EdgeEnter:
            {
                var edge = (ScreenEdge)ev.Flags;
                int norm = edge is ScreenEdge.Left or ScreenEdge.Right ? ev.Dy : ev.Dx;
                BeginRemoteTargetSession(remoteControllerNodeId ?? "", edge, norm);
                break;
            }

            case InputEventKind.MouseRel:
                watchdog.RecordActivity(now);
                SendMouseInput(ev.Dx, ev.Dy, 0, MOUSEEVENTF_MOVE);
                CheckReturnEdgeAfterMove();
                break;

            case InputEventKind.MouseAbs:
                watchdog.RecordActivity(now);
                SendMouseInput(ev.Dx, ev.Dy, 0, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
                CheckReturnEdgeAfterMove();
                break;

            case InputEventKind.MouseButton:
            {
                bool down = (ev.Flags & (ushort)InputEventFlags.Pressed) != 0;
                watchdog.RecordMouseButton(ev.HidUsage, down, now);
                InjectMouseButton(ev.HidUsage, down);
                break;
            }

            case InputEventKind.MouseWheel:
                watchdog.RecordActivity(now);
                if (ev.Dy != 0)
                    SendMouseInput(0, 0, unchecked((uint)ev.Dy), MOUSEEVENTF_WHEEL);
                if (ev.Dx != 0)
                    SendMouseInput(0, 0, unchecked((uint)ev.Dx), MOUSEEVENTF_HWHEEL);
                break;

            case InputEventKind.Key:
            {
                bool down = (ev.Flags & (ushort)InputEventFlags.Pressed) != 0;
                bool swap = (ev.Flags & (ushort)InputEventFlags.SwapCtrlCmd) != 0;
                var (hid, _) = HidKeyMap.ApplySwapCtrlCmd(ev.HidUsage, ev.Modifiers, swap);
                watchdog.RecordKey(hid, down, now);
                InjectHidKey(hid, down);
                break;
            }

            case InputEventKind.UnicodeText:
                watchdog.RecordActivity(now);
                if (!string.IsNullOrEmpty(unicodeText))
                    InjectUnicodeText(unicodeText);
                break;
        }
    }

    public void ForceReleaseAllInjected()
    {
        var (keys, buttons) = watchdog.ReleaseAll();
        lock (stateGate)
        {
            remoteControllerNodeId = null;
            returnEdge = null;
        }

        if (!OperatingSystem.IsWindows()) return;
        foreach (ushort btn in buttons)
            InjectMouseButton(btn, down: false);
        foreach (ushort hid in keys)
            InjectHidKey(hid, down: false);
    }

    private void PollWatchdog()
    {
        var (timedOut, keys, buttons) = watchdog.CheckTimeout(Environment.TickCount64, KvmInputWatchdog.DefaultTimeoutMs);
        if (!timedOut) return;

        lock (stateGate)
        {
            remoteControllerNodeId = null;
            returnEdge = null;
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (ushort btn in buttons)
                InjectMouseButton(btn, down: false);
            foreach (ushort hid in keys)
                InjectHidKey(hid, down: false);
        }
        Log?.Invoke($"KVM 500ms watchdog auto-released {keys.Length} key(s) and {buttons.Length} button(s).");
    }

    private void PollEdgeDwell()
    {
        if (!running || disposed) return;

        if ((++metricsPollCounter % 33) == 0)
        {
            var currentMetrics = ReadLocalScreenMetrics();
            var prev = lastObservedMetrics;
            if (prev is null || !ScreenMetricsEqual(prev, currentMetrics))
            {
                lastObservedMetrics = currentMetrics;
                if (prev is not null)
                    ScreenMetricsChanged?.Invoke(currentMetrics);
            }
        }

        if (!edgeDwellEnabled || capturingForRemote) return;
        if (Environment.TickCount64 < Volatile.Read(ref exitCaptureCooldownUntilTickMs))
        {
            lock (dwellGate) dwell.Reset();
            return;
        }

        ScreenEdge? candidate;
        bool ready;
        lock (dwellGate)
        {
            candidate = dwell.ActiveEdge;
            ready = candidate is not null && dwell.IsReady(Environment.TickCount64, edgeDwellMs);
        }
        if (!ready || candidate is not { } edge || !GetCursorPos(out var pt)) return;

        var metrics = ReadLocalScreenMetrics();
        if (MeshLayoutEngine.DetectOuterEdgeForMonitors(pt.X, pt.Y, metrics, thresholdPx: 1) != edge)
        {
            lock (dwellGate) dwell.Reset();
            return;
        }

        int effectiveDeadZone = allowCornerCrossing ? 0 : cornerDeadZonePx;
        var decision = layout.ResolveEdgeCrossing(
            localNodeId, edge, pt.X - metrics.OriginX, pt.Y - metrics.OriginY, effectiveDeadZone);
        if (decision is not null && !capturingForRemote)
        {
            lock (dwellGate) dwell.Reset();
            EdgeCrossed?.Invoke(decision);
        }
    }

    private void CheckReturnEdgeAfterMove()
    {
        ScreenEdge? expectedEdge;
        lock (stateGate) expectedEdge = returnEdge;
        if (expectedEdge is null || !GetCursorPos(out var pt)) return;

        var metrics = ReadLocalScreenMetrics();
        int left = metrics.OriginX;
        int top = metrics.OriginY;
        int right = metrics.OriginX + Math.Max(metrics.Width, 1) - 1;
        int bottom = metrics.OriginY + Math.Max(metrics.Height, 1) - 1;
        bool hit = expectedEdge switch
        {
            ScreenEdge.Left => pt.X <= left,
            ScreenEdge.Right => pt.X >= right,
            ScreenEdge.Top => pt.Y <= top,
            ScreenEdge.Bottom => pt.Y >= bottom,
            _ => false
        };
        if (!hit) return;

        double frac = expectedEdge is ScreenEdge.Left or ScreenEdge.Right
            ? Math.Clamp((double)(pt.Y - metrics.OriginY) / Math.Max(metrics.Height - 1, 1), 0.0, 1.0)
            : Math.Clamp((double)(pt.X - metrics.OriginX) / Math.Max(metrics.Width - 1, 1), 0.0, 1.0);
        int norm = (int)Math.Round(frac * 65535.0);
        ForceReleaseAllInjected();
        ReturnEdgeHit?.Invoke(expectedEdge.Value, norm);
    }

    private unsafe void RunHookLoop()
    {
        hookThreadId = GetCurrentThreadId();
        nint mod = GetModuleHandleW(null);
        delegate* unmanaged[Stdcall]<int, nint, nint, nint> mouseProc = &LowLevelMouseProc;
        delegate* unmanaged[Stdcall]<int, nint, nint, nint> keyProc = &LowLevelKeyboardProc;

        mouseHook = SetWindowsHookExW(WH_MOUSE_LL, (nint)mouseProc, mod, 0);
        keyboardHook = SetWindowsHookExW(WH_KEYBOARD_LL, (nint)keyProc, mod, 0);

        if (mouseHook == nint.Zero || keyboardHook == nint.Zero)
            Log?.Invoke($"Windows KVM hooks partially unavailable (mouse={mouseHook != 0}, key={keyboardHook != 0}, err={Marshal.GetLastPInvokeError()})");

        try
        {
            while (running && GetMessageW(out var msg, nint.Zero, 0, 0) > 0)
            {
                TranslateMessage(in msg);
                DispatchMessageW(in msg);
            }
        }
        finally
        {
            if (mouseHook != nint.Zero) { UnhookWindowsHookEx(mouseHook); mouseHook = nint.Zero; }
            if (keyboardHook != nint.Zero) { UnhookWindowsHookEx(keyboardHook); keyboardHook = nint.Zero; }
            hookThreadId = 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint LowLevelMouseProc(int nCode, nint wParam, nint lParam)
    {
        var self = Volatile.Read(ref activeInstance);
        if (nCode >= 0 && self is not null && self.HandleLowLevelMouse((uint)wParam, lParam))
            return 1;
        return CallNextHookEx(nint.Zero, nCode, wParam, lParam);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint LowLevelKeyboardProc(int nCode, nint wParam, nint lParam)
    {
        var self = Volatile.Read(ref activeInstance);
        if (nCode >= 0 && self is not null && self.HandleLowLevelKeyboard((uint)wParam, lParam))
            return 1;
        return CallNextHookEx(nint.Zero, nCode, wParam, lParam);
    }

    private unsafe bool HandleLowLevelMouse(uint msg, nint lParam)
    {
        var info = *(MSLLHOOKSTRUCT*)lParam;
        if (info.dwExtraInfo == BackThreadInjectTag || (info.flags & LLMHF_INJECTED) != 0)
            return false;

        ulong ts = (ulong)(Stopwatch.GetTimestamp() * 1_000_000L / Stopwatch.Frequency);
        if (!capturingForRemote)
        {
            if (msg == WM_MOUSEMOVE)
            {
                long nowMs = Environment.TickCount64;
                if (nowMs < Volatile.Read(ref exitCaptureCooldownUntilTickMs))
                {
                    lock (dwellGate) dwell.Reset();
                    return false;
                }

                var metrics = ReadLocalScreenMetrics();
                ScreenEdge? edge = MeshLayoutEngine.DetectOuterEdgeForMonitors(info.pt.X, info.pt.Y, metrics, thresholdPx: 1);

                bool crossed;
                lock (dwellGate)
                    crossed = dwell.Update(edge, nowMs, edgeDwellMs);
                if (crossed && edge is not null)
                {
                    int effectiveDeadZone = allowCornerCrossing ? 0 : cornerDeadZonePx;
                    var decision = layout.ResolveEdgeCrossing(
                        localNodeId, edge.Value, info.pt.X - metrics.OriginX, info.pt.Y - metrics.OriginY, effectiveDeadZone);
                    if (decision is not null)
                    {
                        lock (dwellGate) dwell.Reset();
                        EdgeCrossed?.Invoke(decision);
                    }
                }
            }
            return false;
        }

        // Capturing for remote peer: suppress local mouse and forward compact binary input event!
        switch (msg)
        {
            case WM_MOUSEMOVE:
            {
                // Measure delta relative to actual OS cursor position rather than assuming SetCursorPos
                // already relocated it on the very first hook tick after edge entry.
                var anchor = GetCursorPos(out var curPt) ? curPt : new POINT { X = parkX, Y = parkY };
                int dx = info.pt.X - anchor.X;
                int dy = info.pt.Y - anchor.Y;
                if (Math.Abs(anchor.X - parkX) > 32 || Math.Abs(anchor.Y - parkY) > 32)
                    SetCursorPos(parkX, parkY);

                if (dx != 0 || dy != 0)
                {
                    if ((Environment.TickCount64 - Volatile.Read(ref enterCaptureTickMs)) < 80 &&
                        (Math.Abs(dx) > 180 || Math.Abs(dy) > 180))
                    {
                        return true;
                    }
                    CapturedInput?.Invoke(new InputEvent(InputEventKind.MouseRel, 0, 0, localModifiers, dx, dy, ts), null);
                }
                return true;
            }
            case WM_LBUTTONDOWN:
            case WM_LBUTTONUP:
                CapturedInput?.Invoke(new InputEvent(InputEventKind.MouseButton,
                    msg == WM_LBUTTONDOWN ? (ushort)InputEventFlags.Pressed : (ushort)0, MouseButtonId.Left, localModifiers, 0, 0, ts), null);
                return true;
            case WM_RBUTTONDOWN:
            case WM_RBUTTONUP:
                CapturedInput?.Invoke(new InputEvent(InputEventKind.MouseButton,
                    msg == WM_RBUTTONDOWN ? (ushort)InputEventFlags.Pressed : (ushort)0, MouseButtonId.Right, localModifiers, 0, 0, ts), null);
                return true;
            case WM_MBUTTONDOWN:
            case WM_MBUTTONUP:
                CapturedInput?.Invoke(new InputEvent(InputEventKind.MouseButton,
                    msg == WM_MBUTTONDOWN ? (ushort)InputEventFlags.Pressed : (ushort)0, MouseButtonId.Middle, localModifiers, 0, 0, ts), null);
                return true;
            case WM_XBUTTONDOWN:
            case WM_XBUTTONUP:
            {
                ushort xBtn = (ushort)(info.mouseData >> 16);
                ushort btnId = xBtn == 2 ? MouseButtonId.X2 : MouseButtonId.X1;
                CapturedInput?.Invoke(new InputEvent(InputEventKind.MouseButton,
                    msg == WM_XBUTTONDOWN ? (ushort)InputEventFlags.Pressed : (ushort)0, btnId, localModifiers, 0, 0, ts), null);
                return true;
            }
            case WM_MOUSEWHEEL:
            {
                short rawDelta = unchecked((short)(info.mouseData >> 16));
                short delta = (short)Math.Clamp((int)Math.Round(rawDelta * scrollSensitivity), short.MinValue, short.MaxValue);
                CapturedInput?.Invoke(new InputEvent(InputEventKind.MouseWheel, (ushort)InputEventFlags.HighRes, 0, localModifiers, 0, delta, ts), null);
                return true;
            }
            case WM_MOUSEHWHEEL:
            {
                short rawDelta = unchecked((short)(info.mouseData >> 16));
                short delta = (short)Math.Clamp((int)Math.Round(rawDelta * scrollSensitivity), short.MinValue, short.MaxValue);
                CapturedInput?.Invoke(new InputEvent(InputEventKind.MouseWheel, (ushort)InputEventFlags.HighRes, 0, localModifiers, delta, 0, ts), null);
                return true;
            }
        }
        return false;
    }

    private unsafe bool HandleLowLevelKeyboard(uint msg, nint lParam)
    {
        var info = *(KBDLLHOOKSTRUCT*)lParam;
        if (info.dwExtraInfo == BackThreadInjectTag)
            return false;

        bool isDown = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
        bool isUp = msg is WM_KEYUP or WM_SYSKEYUP;
        if (!isDown && !isUp) return false;

        // Global Ctrl+Alt+I quick-jump toggle to jump straight into/out of iPhone without dragging across an edge.
        if (quickJumpHotkeyEnabled &&
            (info.flags & LLKHF_INJECTED) == 0 &&
            info.vkCode == 0x49 /* VK_I */ &&
            (GetAsyncKeyState(0x11 /* VK_CONTROL */) & 0x8000) != 0 &&
            (GetAsyncKeyState(0x12 /* VK_MENU */) & 0x8000) != 0)
        {
            if (isDown)
                QuickJumpHotkeyPressed?.Invoke();
            return true;
        }

        if (!capturingForRemote)
            return false;

        ulong ts = (ulong)(Stopwatch.GetTimestamp() * 1_000_000L / Stopwatch.Frequency);

        // Vietnamese IME (UniKey/EVKey/Windows Telex) often injects composed Unicode via VK_PACKET.
        if (info.vkCode == VK_PACKET && isDown)
        {
            char ch = (char)(info.scanCode & 0xFFFF);
            if (ch != '\0')
                CapturedInput?.Invoke(new InputEvent(InputEventKind.UnicodeText, 0, 0, localModifiers, 0, 0, ts), ch.ToString());
            return true;
        }

        if ((info.flags & LLKHF_INJECTED) != 0)
            return false;

        bool isExtended = (info.flags & LLKHF_EXTENDED) != 0;
        ushort hid = HidKeyMap.WindowsVkToHid((ushort)info.vkCode, isExtended);
        if (hid == 0) return true;

        UpdateLocalModifiers(hid, isDown);

        if (isDown && failsafe.CheckKeyDown(hid, localModifiers, Environment.TickCount64))
        {
            ExitRemoteCapture(warpPoint: null);
            FailsafeReleased?.Invoke();
            return true;
        }

        ushort flags = isDown ? (ushort)InputEventFlags.Pressed : (ushort)0;
        if (swapCtrlCmdForTarget)
            flags |= (ushort)InputEventFlags.SwapCtrlCmd;

        CapturedInput?.Invoke(new InputEvent(InputEventKind.Key, flags, hid, localModifiers, 0, 0, ts), null);
        return true;
    }

    private void UpdateLocalModifiers(ushort hid, bool down)
    {
        InputModifiers bit = hid switch
        {
            HidKeyMap.HidLeftCtrl => InputModifiers.LeftCtrl,
            HidKeyMap.HidLeftShift => InputModifiers.LeftShift,
            HidKeyMap.HidLeftAlt => InputModifiers.LeftAlt,
            HidKeyMap.HidLeftGui => InputModifiers.LeftMeta,
            HidKeyMap.HidRightCtrl => InputModifiers.RightCtrl,
            HidKeyMap.HidRightShift => InputModifiers.RightShift,
            HidKeyMap.HidRightAlt => InputModifiers.RightAlt,
            HidKeyMap.HidRightGui => InputModifiers.RightMeta,
            _ => InputModifiers.None
        };
        if (bit == InputModifiers.None) return;
        if (down) localModifiers |= bit;
        else localModifiers &= ~bit;
    }

    private static unsafe void SendMouseInput(int dx, int dy, uint mouseData, uint flags)
    {
        var input = new INPUT
        {
            Type = INPUT_MOUSE,
            Data = new INPUTUNION
            {
                Mouse = new MOUSEINPUT
                {
                    Dx = dx,
                    Dy = dy,
                    MouseData = mouseData,
                    DwFlags = flags,
                    Time = 0,
                    DwExtraInfo = BackThreadInjectTag
                }
            }
        };
        SendInput(1, &input, sizeof(INPUT));
    }

    private static void InjectMouseButton(ushort buttonId, bool down)
    {
        uint flags;
        uint data = 0;
        switch (buttonId)
        {
            case MouseButtonId.Left:
                flags = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
                break;
            case MouseButtonId.Right:
                flags = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP;
                break;
            case MouseButtonId.Middle:
                flags = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP;
                break;
            case MouseButtonId.X1:
                flags = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP;
                data = 1;
                break;
            case MouseButtonId.X2:
                flags = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP;
                data = 2;
                break;
            default:
                return;
        }
        SendMouseInput(0, 0, data, flags);
    }

    private static void InjectHidKey(ushort hidUsage, bool down)
    {
        if (!HidKeyMap.TryHidToWindowsVk(hidUsage, out ushort vk, out bool extended))
            return;

        // Avoid KEYEVENTF_SCANCODE for Win/Apps/PrintScreen/Pause where MapVirtualKeyW scancodes vary across layouts.
        bool useVirtualKeyOnly = vk is 0x5B or 0x5C or 0x5D or 0x2C or 0x13;
        if (useVirtualKeyOnly)
        {
            InjectRawVirtualKey(vk, extended, down);
            return;
        }

        uint scan = MapVirtualKeyW(vk, 0);
        uint flags = (down ? 0u : KEYEVENTF_KEYUP) | (extended ? KEYEVENTF_EXTENDEDKEY : 0u);
        if (scan != 0) flags |= KEYEVENTF_SCANCODE;

        InjectKeyboardInput(scan != 0 ? (ushort)0 : vk, (ushort)scan, flags);
    }

    private static void InjectRawVirtualKey(ushort vk, bool extended, bool down)
    {
        uint flags = (down ? 0u : KEYEVENTF_KEYUP) | (extended ? KEYEVENTF_EXTENDEDKEY : 0u);
        InjectKeyboardInput(vk, 0, flags);
    }

    private static unsafe void InjectKeyboardInput(ushort vk, ushort scan, uint flags)
    {
        var input = new INPUT
        {
            Type = INPUT_KEYBOARD,
            Data = new INPUTUNION
            {
                Keyboard = new KEYBDINPUT
                {
                    WVk = vk,
                    WScan = scan,
                    DwFlags = flags,
                    Time = 0,
                    DwExtraInfo = BackThreadInjectTag
                }
            }
        };
        SendInput(1, &input, sizeof(INPUT));
    }

    private static unsafe void InjectUnicodeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        // Inject each UTF-16 code unit (handles Vietnamese composed chars + surrogate pairs cleanly).
        var inputs = new INPUT[text.Length * 2];
        int n = 0;
        foreach (char ch in text)
        {
            inputs[n++] = new INPUT
            {
                Type = INPUT_KEYBOARD,
                Data = new INPUTUNION
                {
                    Keyboard = new KEYBDINPUT
                    {
                        WVk = 0,
                        WScan = ch,
                        DwFlags = KEYEVENTF_UNICODE,
                        Time = 0,
                        DwExtraInfo = BackThreadInjectTag
                    }
                }
            };
            inputs[n++] = new INPUT
            {
                Type = INPUT_KEYBOARD,
                Data = new INPUTUNION
                {
                    Keyboard = new KEYBDINPUT
                    {
                        WVk = 0,
                        WScan = ch,
                        DwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP,
                        Time = 0,
                        DwExtraInfo = BackThreadInjectTag
                    }
                }
            };
        }

        fixed (INPUT* ptr = inputs)
        {
            SendInput((uint)n, ptr, sizeof(INPUT));
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Stop();
    }

    // Native Win32 structs & AOT-safe LibraryImport declarations
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public uint CbSize; public RECT RcMonitor; public RECT RcWork; public uint DwFlags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public nint hwnd; public uint message; public nint wParam; public nint lParam; public uint time; public POINT pt; public uint lPrivate; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData; public uint flags; public uint time; public nuint dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT { public uint vkCode; public uint scanCode; public uint flags; public uint time; public nuint dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int Dx; public int Dy; public uint MouseData; public uint DwFlags; public uint Time; public nuint DwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort WVk; public ushort WScan; public uint DwFlags; public uint Time; public nuint DwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT { public uint UMsg; public ushort WParamL; public ushort WParamH; }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT Mouse;
        [FieldOffset(0)] public KEYBDINPUT Keyboard;
        [FieldOffset(0)] public HARDWAREINPUT Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public INPUTUNION Data;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? moduleName);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint SetWindowsHookExW(int idHook, nint lpfn, nint hMod, uint dwThreadId);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWindowsHookEx(nint hhk);

    [LibraryImport("user32.dll")]
    private static partial nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateMessage(in MSG lpMsg);

    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(in MSG lpMsg);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostThreadMessageW(uint idThread, uint msg, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int nIndex);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessDpiAwarenessContext(nint value);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out POINT lpPoint);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetCursorPos(int x, int y);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ClipCursor(in RECT lpRect);

    [LibraryImport("user32.dll", EntryPoint = "ClipCursor")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ClipCursorNull(nint lpRect);

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int vKey);

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromPoint(POINT pt, uint dwFlags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO lpmi);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumDisplayMonitors(nint hdc, nint lprcClip, nint lpfnEnum, nint dwData);

    [LibraryImport("user32.dll")]
    private static partial uint MapVirtualKeyW(uint uCode, uint uMapType);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static unsafe partial uint SendInput(uint cInputs, INPUT* pInputs, int cbSize);
}
