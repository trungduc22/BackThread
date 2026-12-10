using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using BackThread.Transport;

namespace BackThread.Host.Mesh;

/// <summary>
/// Native AOT-safe Win32 OLE Drag &amp; Drop backend for Cross-OS Seamless File Drag:
/// 1. 2px invisible borderless screen-edge drop catchers (<c>IDropTarget</c> via <c>RegisterDragDrop</c>) — zero Explorer injection.
/// 2. True native OS drag source (<c>DoDragDrop</c> + <c>IDataObject</c> + <c>IAsyncOperation</c> +
///    <c>CFSTR_FILEDESCRIPTORW</c> / <c>CFSTR_FILECONTENTS</c> <c>IStream</c>) so Explorer, Desktop, Chrome, Discord, and VS Code
///    natively highlight and accept drops without freezing the shell UI.
/// Always enforces Copy semantics (<c>DROPEFFECT_COPY</c>).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsFileDragBackend : IDisposable
{
    private const int S_OK = 0;
    private const int S_FALSE = 1;
    private const int E_NOTIMPL = unchecked((int)0x80004001);
    private const int E_NOINTERFACE = unchecked((int)0x80004002);
    private const int E_INVALIDARG = unchecked((int)0x80070057);
    private const int DV_E_FORMATETC = unchecked((int)0x80040064);
    private const int DV_E_TYMED = unchecked((int)0x80040069);
    private const int DV_E_LINDEX = unchecked((int)0x80040068);
    private const int DRAGDROP_S_DROP = 0x00040100;
    private const int DRAGDROP_S_CANCEL = 0x00040101;
    private const int DRAGDROP_S_USEDEFAULTCURSORS = 0x00040102;
    private const int STG_E_INVALIDFUNCTION = unchecked((int)0x80030001);

    private const uint DROPEFFECT_NONE = 0;
    private const uint DROPEFFECT_COPY = 1;
    private const uint MK_LBUTTON = 0x0001;
    private const uint CF_HDROP = 15;
    private const uint TYMED_HGLOBAL = 1;
    private const uint TYMED_ISTREAM = 4;
    private const uint DVASPECT_CONTENT = 1;
    private const uint DATADIR_GET = 1;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint GMEM_ZEROINIT = 0x0040;
    private const uint FD_ATTRIBUTES = 0x00000004;
    private const uint FD_WRITETIME = 0x00000020;
    private const uint FD_FILESIZE = 0x00000040;
    private const uint FD_PROGRESSUI = 0x00004000;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

    private const uint WS_POPUP = 0x80000000;
    private const uint WS_VISIBLE = 0x10000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint LWA_ALPHA = 0x00000002;
    private const uint WM_QUIT = 0x0012;
    private const uint WM_APP_REBUILD_EDGES = 0x8042;
    private const uint WM_APP_ASYNC_DONE = 0x8043;
    private const int EdgeThicknessPx = 2;

    private static readonly Guid IID_IDropTarget = new("00000122-0000-0000-C000-000000000046");
    private static readonly Guid IID_IDropSource = new("00000121-0000-0000-C000-000000000046");
    private static readonly Guid IID_IDataObject = new("0000010E-0000-0000-C000-000000000046");
    private static readonly Guid IID_IEnumFORMATETC = new("00000103-0000-0000-C000-000000000046");
    private static readonly Guid IID_IDataObjectAsyncCapability = new("3D8B0590-F691-11D2-8EA9-006097DF5BD4");
    private static readonly Guid IID_ISequentialStream = new("0C733A30-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IID_IStream = new("0000000C-0000-0000-C000-000000000046");

    private static readonly StrategyBasedComWrappers Com = new();

    /// <summary>
    /// Returns a properly QueryInterface'd COM interface pointer (NOT raw IUnknown*) for Win32 OLE APIs.
    /// Caller owns the returned COM reference and must call Marshal.Release when done.
    /// </summary>
    internal static nint GetComInterfacePointer(object managed, Guid iid)
    {
        nint unk = Com.GetOrCreateComInterfaceForObject(managed, CreateComInterfaceFlags.None);
        try
        {
            int hr = Marshal.QueryInterface(unk, in iid, out nint specific);
            if (hr < 0 || specific == nint.Zero)
                Marshal.ThrowExceptionForHR(hr < 0 ? hr : E_NOINTERFACE);
            return specific;
        }
        finally
        {
            Marshal.Release(unk);
        }
    }

    private readonly string className = "BackThreadEdgeDrop_" + Environment.ProcessId + "_" + Guid.NewGuid().ToString("N")[..6];
    private readonly Lock edgeGate = new();
    private readonly Dictionary<ScreenEdge, (nint Hwnd, EdgeDropTarget Target)> edgeWindows = new();
    private ScreenEdge[] desiredEdges = [];
    private Thread? staThread;
    private uint staThreadId;
    private volatile bool running;
    private volatile bool disposed;

    public event Action<ScreenEdge, string[], int, int>? EdgeFilesDragged;
    public event Action<string>? Log;

    public void Start(ScreenEdge[] activeEdges)
    {
        if (disposed || !OperatingSystem.IsWindows()) return;
        lock (edgeGate) desiredEdges = activeEdges.Distinct().ToArray();

        if (running)
        {
            uint tid = Volatile.Read(ref staThreadId);
            if (tid != 0) PostThreadMessageW(tid, WM_APP_REBUILD_EDGES, 0, 0);
            return;
        }

        running = true;
        staThread = new Thread(RunEdgeStaLoop)
        {
            IsBackground = true,
            Name = "BackThread.EdgeDropCatcher"
        };
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
    }

    public void UpdateEdges(ScreenEdge[] activeEdges)
    {
        lock (edgeGate) desiredEdges = activeEdges.Distinct().ToArray();
        uint tid = Volatile.Read(ref staThreadId);
        if (running && tid != 0)
            PostThreadMessageW(tid, WM_APP_REBUILD_EDGES, 0, 0);
    }

    public void Stop()
    {
        if (!running) return;
        running = false;
        uint tid = Volatile.Read(ref staThreadId);
        if (tid != 0) PostThreadMessageW(tid, WM_QUIT, 0, 0);
        if (staThread is { IsAlive: true } t && t != Thread.CurrentThread)
            t.Join(TimeSpan.FromSeconds(2));
        staThread = null;
    }

    /// <summary>
    /// Initiates a true native Windows OLE <c>DoDragDrop</c> session with <c>IAsyncOperation</c> and virtual file
    /// descriptors (<c>CFSTR_FILEDESCRIPTORW</c> / <c>CFSTR_FILECONTENTS</c>) so Explorer, Desktop, Chrome, Discord,
    /// and VS Code natively highlight and accept the cross-OS drop.
    /// </summary>
    public void StartNativeVirtualDropSession(
        BulkDragOfferManifest offer,
        Func<int, CancellationToken, Task<Stream>> openItemStreamAsync,
        Func<int, CancellationToken, Task<string>>? materializeDirectoryAsync,
        Action<string>? onCompleted,
        CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || disposed || offer.Items.Length == 0) return;

        var dragThread = new Thread(() =>
        {
            uint dragTid = GetCurrentThreadId();
            int hrInit = OleInitialize(nint.Zero);
            if (hrInit < 0)
            {
                Log?.Invoke($"OleInitialize failed for virtual drag session (0x{hrInit:X8})");
                return;
            }
            int asyncHr = S_OK;
            uint asyncEffects = DROPEFFECT_NONE;
            using var cancelReg = ct.Register(() => PostThreadMessageW(dragTid, WM_QUIT, 0, 0));
            try
            {
                var dataObject = new VirtualFileDataObject(
                    offer,
                    openItemStreamAsync,
                    materializeDirectoryAsync,
                    ct,
                    onAsyncEnded: (resultHr, effects) =>
                    {
                        asyncHr = resultHr;
                        asyncEffects = effects;
                        PostThreadMessageW(dragTid, WM_APP_ASYNC_DONE, 0, 0);
                    });
                var dropSource = new VirtualDropSource(ct);
                nint dataPtr = GetComInterfacePointer(dataObject, IID_IDataObject);
                nint sourcePtr = GetComInterfacePointer(dropSource, IID_IDropSource);
                try
                {
                    // Ensure MK_LBUTTON is pressed when starting a cross-OS drag so DoDragDrop tracks
                    // the remote mouse movement instead of immediately exiting on millisecond 0.
                    if (!WindowsKvmBackend.IsLeftMouseButtonDown())
                        WindowsKvmBackend.InjectTaggedLeftMouseDown();

                    int hr = DoDragDrop(dataPtr, sourcePtr, DROPEFFECT_COPY, out uint effect);

                    if (dataObject.IsInAsyncOperation)
                    {
                        // Keep the STA message pump alive while Explorer's background copy thread calls
                        // into our marshalled IDataObject / IStream COM proxies until EndOperation fires!
                        using var safetyTimer = new Timer(_ => PostThreadMessageW(dragTid, WM_QUIT, 0, 0), null, TimeSpan.FromMinutes(10), Timeout.InfiniteTimeSpan);
                        while (dataObject.IsInAsyncOperation && !ct.IsCancellationRequested && GetMessageW(out var msg, nint.Zero, 0, 0) > 0)
                        {
                            if (msg.message == WM_APP_ASYNC_DONE)
                                break;
                            TranslateMessage(in msg);
                            DispatchMessageW(in msg);
                        }
                        onCompleted?.Invoke(asyncHr >= 0 && (asyncEffects & DROPEFFECT_COPY) != 0 ? "dropped" : "cancelled");
                    }
                    else
                    {
                        onCompleted?.Invoke(hr == DRAGDROP_S_DROP && (effect & DROPEFFECT_COPY) != 0 ? "dropped" : "cancelled");
                    }
                }
                finally
                {
                    Marshal.Release(sourcePtr);
                    Marshal.Release(dataPtr);
                }
            }
            catch (Exception ex)
            {
                Log?.Invoke("Native Windows virtual drag error: " + ex.Message);
                onCompleted?.Invoke("failed");
            }
            finally
            {
                OleUninitialize();
            }
        })
        {
            IsBackground = true,
            Name = "BackThread.VirtualDropSource"
        };
        dragThread.SetApartmentState(ApartmentState.STA);
        dragThread.Start();
    }

    private unsafe void RunEdgeStaLoop()
    {
        staThreadId = GetCurrentThreadId();
        int hrOle = OleInitialize(nint.Zero);
        if (hrOle < 0)
        {
            Log?.Invoke($"OleInitialize failed on edge catcher thread (0x{hrOle:X8})");
            running = false;
            staThreadId = 0;
            return;
        }

        nint hInst = GetModuleHandleW(null);
        delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint> wndProc = &EdgeWndProc;
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)sizeof(WNDCLASSEXW),
            lpfnWndProc = (nint)wndProc,
            hInstance = hInst
        };
        bool classRegistered = false;
        fixed (char* namePtr = className)
        {
            wc.lpszClassName = (nint)namePtr;
            classRegistered = RegisterClassExW(in wc) != 0;
        }

        if (!classRegistered)
        {
            Log?.Invoke("Failed to register 2px edge drop catcher window class.");
            OleUninitialize();
            running = false;
            staThreadId = 0;
            return;
        }

        try
        {
            RebuildEdgeWindows(hInst);

            while (running && GetMessageW(out var msg, nint.Zero, 0, 0) > 0)
            {
                if (msg.message == WM_APP_REBUILD_EDGES)
                {
                    RebuildEdgeWindows(hInst);
                    continue;
                }
                TranslateMessage(in msg);
                DispatchMessageW(in msg);
            }
        }
        finally
        {
            DestroyAllEdgeWindows();
            UnregisterClassW(className, hInst);
            OleUninitialize();
            staThreadId = 0;
        }
    }

    private void RebuildEdgeWindows(nint hInst)
    {
        DestroyAllEdgeWindows();
        ScreenEdge[] edges;
        lock (edgeGate) edges = desiredEdges;
        if (edges.Length == 0) return;

        var metrics = WindowsKvmBackend.ReadLocalScreenMetrics();
        foreach (var edge in edges)
        {
            var (x, y, w, h) = edge switch
            {
                ScreenEdge.Left => (metrics.OriginX, metrics.OriginY + 24, EdgeThicknessPx, Math.Max(64, metrics.Height - 48)),
                ScreenEdge.Right => (metrics.OriginX + Math.Max(0, metrics.Width - EdgeThicknessPx), metrics.OriginY + 24, EdgeThicknessPx, Math.Max(64, metrics.Height - 48)),
                ScreenEdge.Top => (metrics.OriginX + 24, metrics.OriginY, Math.Max(64, metrics.Width - 48), EdgeThicknessPx),
                ScreenEdge.Bottom => (metrics.OriginX + 24, metrics.OriginY + Math.Max(0, metrics.Height - EdgeThicknessPx), Math.Max(64, metrics.Width - 48), EdgeThicknessPx),
                _ => (0, 0, 0, 0)
            };
            if (w <= 0 || h <= 0) continue;

            nint hwnd = CreateWindowExW(
                WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED,
                className,
                "BackThreadEdge",
                WS_POPUP | WS_VISIBLE,
                x, y, w, h,
                nint.Zero, nint.Zero, hInst, nint.Zero);
            if (hwnd == nint.Zero) continue;

            // Alpha = 1/255: completely invisible to the eye, yet Windows still hit-tests it for native OLE Drag & Drop.
            SetLayeredWindowAttributes(hwnd, 0, 1, LWA_ALPHA);

            var target = new EdgeDropTarget(edge, (e, paths, px, py) => EdgeFilesDragged?.Invoke(e, paths, px, py));
            nint targetPtr = GetComInterfacePointer(target, IID_IDropTarget);
            try
            {
                int hr = RegisterDragDrop(hwnd, targetPtr);
                if (hr < 0)
                {
                    DestroyWindow(hwnd);
                    continue;
                }
            }
            finally
            {
                Marshal.Release(targetPtr);
            }

            edgeWindows[edge] = (hwnd, target);
        }
    }

    private void DestroyAllEdgeWindows()
    {
        foreach (var (_, (hwnd, _)) in edgeWindows)
        {
            try { RevokeDragDrop(hwnd); } catch { }
            try { DestroyWindow(hwnd); } catch { }
        }
        edgeWindows.Clear();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint EdgeWndProc(nint hwnd, uint msg, nint wParam, nint lParam)
        => DefWindowProcW(hwnd, msg, wParam, lParam);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Stop();
    }

    // ==================== Native AOT COM Interfaces ====================

    [GeneratedComInterface, Guid("00000122-0000-0000-C000-000000000046")]
    internal partial interface IOleDropTarget
    {
        [PreserveSig] int DragEnter(nint pDataObj, uint grfKeyState, long pt, ref uint pdwEffect);
        [PreserveSig] int DragOver(uint grfKeyState, long pt, ref uint pdwEffect);
        [PreserveSig] int DragLeave();
        [PreserveSig] int Drop(nint pDataObj, uint grfKeyState, long pt, ref uint pdwEffect);
    }

    [GeneratedComInterface, Guid("00000121-0000-0000-C000-000000000046")]
    internal partial interface IOleDropSource
    {
        [PreserveSig] int QueryContinueDrag(int fEscapePressed, uint grfKeyState);
        [PreserveSig] int GiveFeedback(uint dwEffect);
    }

    [GeneratedComInterface, Guid("0000010E-0000-0000-C000-000000000046")]
    internal partial interface IOleDataObject
    {
        [PreserveSig] int GetData(in FORMATETC pformatetcIn, out STGMEDIUM pmedium);
        [PreserveSig] int GetDataHere(in FORMATETC pformatetc, ref STGMEDIUM pmedium);
        [PreserveSig] int QueryGetData(in FORMATETC pformatetc);
        [PreserveSig] int GetCanonicalFormatEtc(in FORMATETC pformatectIn, out FORMATETC pformatetcOut);
        [PreserveSig] int SetData(in FORMATETC pformatetc, in STGMEDIUM pmedium, int fRelease);
        [PreserveSig] int EnumFormatEtc(uint dwDirection, out nint ppenumFormatEtc);
        [PreserveSig] int DAdvise(in FORMATETC pformatetc, uint advf, nint pAdvSink, out uint pdwConnection);
        [PreserveSig] int DUnadvise(uint dwConnection);
        [PreserveSig] int EnumDAdvise(out nint ppenumAdvise);
    }

    [GeneratedComInterface, Guid("00000103-0000-0000-C000-000000000046")]
    internal partial interface IOleEnumFormatEtc
    {
        [PreserveSig] unsafe int Next(uint celt, FORMATETC* rgelt, uint* pceltFetched);
        [PreserveSig] int Skip(uint celt);
        [PreserveSig] int Reset();
        [PreserveSig] int Clone(out nint ppenum);
    }

    [GeneratedComInterface, Guid("3D8B0590-F691-11D2-8EA9-006097DF5BD4")]
    internal partial interface IDataObjectAsyncCapability
    {
        [PreserveSig] int SetAsyncMode(int fDoOpAsync);
        [PreserveSig] int GetAsyncMode(out int pfIsOpAsync);
        [PreserveSig] int StartOperation(nint pbcReserved);
        [PreserveSig] int InOperation(out int pfInAsyncOp);
        [PreserveSig] int EndOperation(int hResult, nint pbcReserved, uint dwEffects);
    }

    [GeneratedComInterface, Guid("0C733A30-2A1C-11CE-ADE5-00AA0044773D")]
    internal partial interface IOleSequentialStream
    {
        [PreserveSig] unsafe int Read(byte* pv, uint cb, uint* pcbRead);
        [PreserveSig] unsafe int Write(byte* pv, uint cb, uint* pcbWritten);
    }

    [GeneratedComInterface, Guid("0000000C-0000-0000-C000-000000000046")]
    internal partial interface IOleStream : IOleSequentialStream
    {
        [PreserveSig] unsafe int Seek(long dlibMove, uint dwOrigin, ulong* plibNewPosition);
        [PreserveSig] int SetSize(ulong libNewSize);
        [PreserveSig] unsafe int CopyTo(nint pstm, ulong cb, ulong* pcbRead, ulong* pcbWritten);
        [PreserveSig] int Commit(uint grfCommitFlags);
        [PreserveSig] int Revert();
        [PreserveSig] int LockRegion(ulong libOffset, ulong cb, uint dwLockType);
        [PreserveSig] int UnlockRegion(ulong libOffset, ulong cb, uint dwLockType);
        [PreserveSig] unsafe int Stat(STATSTG* pstatstg, uint grfStatFlag);
        [PreserveSig] int Clone(out nint ppstm);
    }

    // ==================== COM Implementations ====================

    [GeneratedComClass]
    internal sealed partial class EdgeDropTarget(ScreenEdge edge, Action<ScreenEdge, string[], int, int> onDragged) : IOleDropTarget
    {
        private bool firedForCurrentDrag;

        public int DragEnter(nint pDataObj, uint grfKeyState, long pt, ref uint pdwEffect)
        {
            firedForCurrentDrag = false;
            pdwEffect = DROPEFFECT_NONE;
            string[] files = ExtractHdropPaths(pDataObj);
            if (files.Length == 0) return S_OK;

            pdwEffect = DROPEFFECT_COPY; // ALWAYS Copy semantics
            int x = unchecked((int)(pt & 0xFFFFFFFF));
            int y = unchecked((int)(pt >> 32));
            firedForCurrentDrag = true;
            onDragged(edge, files, x, y);
            return S_OK;
        }

        public int DragOver(uint grfKeyState, long pt, ref uint pdwEffect)
        {
            pdwEffect = firedForCurrentDrag ? DROPEFFECT_COPY : DROPEFFECT_NONE;
            return S_OK;
        }

        public int DragLeave()
        {
            firedForCurrentDrag = false;
            return S_OK;
        }

        public int Drop(nint pDataObj, uint grfKeyState, long pt, ref uint pdwEffect)
        {
            pdwEffect = DROPEFFECT_COPY;
            if (!firedForCurrentDrag)
            {
                string[] files = ExtractHdropPaths(pDataObj);
                if (files.Length > 0)
                {
                    int x = unchecked((int)(pt & 0xFFFFFFFF));
                    int y = unchecked((int)(pt >> 32));
                    onDragged(edge, files, x, y);
                }
            }
            firedForCurrentDrag = false;
            return S_OK;
        }

        private static unsafe string[] ExtractHdropPaths(nint pDataObj)
        {
            if (pDataObj == nint.Zero) return [];
            try
            {
                if (Com.GetOrCreateObjectForComInstance(pDataObj, CreateObjectFlags.None) is not IOleDataObject dataObj)
                    return [];
                var fmt = new FORMATETC
                {
                    cfFormat = (ushort)CF_HDROP,
                    ptd = nint.Zero,
                    dwAspect = DVASPECT_CONTENT,
                    lindex = -1,
                    tymed = TYMED_HGLOBAL
                };
                if (dataObj.GetData(in fmt, out var medium) < 0 || medium.unionmember == nint.Zero)
                    return [];
                try
                {
                    uint count = DragQueryFileW(medium.unionmember, 0xFFFFFFFFu, null, 0);
                    if (count == 0 || count > 256) return [];
                    var list = new List<string>((int)count);
                    for (uint i = 0; i < count; i++)
                    {
                        uint chars = DragQueryFileW(medium.unionmember, i, null, 0);
                        if (chars == 0 || chars > 32767) continue;
                        char[] buf = new char[chars + 1];
                        fixed (char* ptr = buf)
                        {
                            uint copied = DragQueryFileW(medium.unionmember, i, ptr, chars + 1);
                            if (copied > 0) list.Add(new string(ptr, 0, (int)copied));
                        }
                    }
                    return list.ToArray();
                }
                finally
                {
                    ReleaseStgMedium(ref medium);
                }
            }
            catch
            {
                return [];
            }
        }
    }

    [GeneratedComClass]
    internal sealed partial class VirtualDropSource(CancellationToken ct) : IOleDropSource
    {
        public int QueryContinueDrag(int fEscapePressed, uint grfKeyState)
        {
            if (fEscapePressed != 0 || ct.IsCancellationRequested)
                return DRAGDROP_S_CANCEL;
            if ((grfKeyState & MK_LBUTTON) == 0)
                return DRAGDROP_S_DROP;
            return S_OK;
        }

        public int GiveFeedback(uint dwEffect) => DRAGDROP_S_USEDEFAULTCURSORS;
    }

    [GeneratedComClass]
    internal sealed partial class VirtualFileDataObject : IOleDataObject, IDataObjectAsyncCapability
    {
        private readonly ushort cfDescriptorW = (ushort)RegisterClipboardFormatW("FileGroupDescriptorW");
        private readonly ushort cfFileContents = (ushort)RegisterClipboardFormatW("FileContents");
        private readonly BulkDragOfferManifest offer;
        private readonly Func<int, CancellationToken, Task<Stream>> openStreamAsync;
        private readonly Func<int, CancellationToken, Task<string>>? materializeDirectoryAsync;
        private readonly CancellationToken ct;
        private readonly Action<int, uint>? onAsyncEnded;
        private readonly bool hasDirectories;
        private readonly bool allowHdrop;
        private int asyncMode = 1; // Win32 BOOL TRUE
        private int inAsyncOp;

        internal bool IsInAsyncOperation => Volatile.Read(ref inAsyncOp) != 0;

        public VirtualFileDataObject(
            BulkDragOfferManifest offer,
            Func<int, CancellationToken, Task<Stream>> openStreamAsync,
            Func<int, CancellationToken, Task<string>>? materializeDirectoryAsync,
            CancellationToken ct,
            Action<int, uint>? onAsyncEnded = null)
        {
            this.offer = offer;
            this.openStreamAsync = openStreamAsync;
            this.materializeDirectoryAsync = materializeDirectoryAsync;
            this.ct = ct;
            this.onAsyncEnded = onAsyncEnded;
            this.hasDirectories = offer.Items.Any(i => i.IsDirectory);
            this.allowHdrop = (hasDirectories || string.Equals(offer.Mode, "speculative", StringComparison.OrdinalIgnoreCase))
                && materializeDirectoryAsync is not null;
        }

        public int SetAsyncMode(int fDoOpAsync) { asyncMode = fDoOpAsync != 0 ? 1 : 0; return S_OK; }
        public int GetAsyncMode(out int pfIsOpAsync) { pfIsOpAsync = asyncMode != 0 ? 1 : 0; return S_OK; }
        public int StartOperation(nint pbcReserved) { Interlocked.Exchange(ref inAsyncOp, 1); return S_OK; }
        public int InOperation(out int pfInAsyncOp) { pfInAsyncOp = Volatile.Read(ref inAsyncOp); return S_OK; }
        public int EndOperation(int hResult, nint pbcReserved, uint dwEffects)
        {
            Interlocked.Exchange(ref inAsyncOp, 0);
            onAsyncEnded?.Invoke(hResult, dwEffects);
            return S_OK;
        }

        public int QueryGetData(in FORMATETC pformatetc)
        {
            if (pformatetc.dwAspect != DVASPECT_CONTENT) return DV_E_FORMATETC;
            if (allowHdrop &&
                pformatetc.cfFormat == CF_HDROP && (pformatetc.tymed & TYMED_HGLOBAL) != 0)
                return S_OK;
            if (!hasDirectories && pformatetc.cfFormat == cfDescriptorW && (pformatetc.tymed & TYMED_HGLOBAL) != 0)
                return S_OK;
            if (!hasDirectories && pformatetc.cfFormat == cfFileContents && (pformatetc.tymed & TYMED_ISTREAM) != 0 &&
                (pformatetc.lindex == -1 || (pformatetc.lindex >= 0 && pformatetc.lindex < offer.Items.Length)))
                return S_OK;
            return DV_E_FORMATETC;
        }

        public unsafe int GetData(in FORMATETC pformatetcIn, out STGMEDIUM pmedium)
        {
            pmedium = default;
            if (allowHdrop &&
                materializeDirectoryAsync is not null &&
                pformatetcIn.cfFormat == CF_HDROP && (pformatetcIn.tymed & TYMED_HGLOBAL) != 0)
            {
                var paths = new List<string>(offer.Items.Length);
                for (int i = 0; i < offer.Items.Length; i++)
                    paths.Add(materializeDirectoryAsync(i, ct).GetAwaiter().GetResult());
                // DROPFILES header (20 bytes) + double-null-terminated UTF-16 path list
                int charCount = paths.Sum(p => p.Length + 1) + 1;
                int bytes = 20 + charCount * 2;
                nint hGlobal = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, (nuint)bytes);
                if (hGlobal == nint.Zero) return unchecked((int)0x8007000E);
                byte* ptr = (byte*)GlobalLock(hGlobal);
                try
                {
                    *(uint*)ptr = 20u;     // pFiles offset
                    *(int*)(ptr + 16) = 1; // fWide = TRUE
                    char* dst = (char*)(ptr + 20);
                    foreach (string p in paths)
                    {
                        for (int c = 0; c < p.Length; c++) *dst++ = p[c];
                        *dst++ = '\0';
                    }
                    *dst = '\0';
                }
                finally
                {
                    GlobalUnlock(hGlobal);
                }
                pmedium = new STGMEDIUM { tymed = TYMED_HGLOBAL, unionmember = hGlobal, pUnkForRelease = nint.Zero };
                return S_OK;
            }
            if (pformatetcIn.cfFormat == cfDescriptorW && (pformatetcIn.tymed & TYMED_HGLOBAL) != 0)
            {
                int count = offer.Items.Length;
                int bytes = 4 + count * sizeof(FILEDESCRIPTORW);
                nint hGlobal = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, (nuint)bytes);
                if (hGlobal == nint.Zero) return unchecked((int)0x8007000E); // E_OUTOFMEMORY
                byte* ptr = (byte*)GlobalLock(hGlobal);
                try
                {
                    *(uint*)ptr = (uint)count;
                    var descPtr = (FILEDESCRIPTORW*)(ptr + 4);
                    for (int i = 0; i < count; i++)
                    {
                        var item = offer.Items[i];
                        var d = new FILEDESCRIPTORW
                        {
                            dwFlags = FD_ATTRIBUTES | FD_WRITETIME | FD_FILESIZE | FD_PROGRESSUI,
                            dwFileAttributes = item.IsDirectory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL,
                            nFileSizeHigh = (uint)((ulong)Math.Max(0, item.Size) >> 32),
                            nFileSizeLow = (uint)((ulong)Math.Max(0, item.Size) & 0xFFFFFFFFu),
                            ftLastWriteTime = ToWin32FileTime(item.ModifiedUnixMs)
                        };
                        string name = item.Name.Length > 259 ? item.Name[..259] : item.Name;
                        for (int c = 0; c < name.Length; c++)
                            d.cFileName[c] = name[c];
                        d.cFileName[name.Length] = '\0';
                        descPtr[i] = d;
                    }
                }
                finally
                {
                    GlobalUnlock(hGlobal);
                }

                pmedium = new STGMEDIUM { tymed = TYMED_HGLOBAL, unionmember = hGlobal, pUnkForRelease = nint.Zero };
                return S_OK;
            }

            if (pformatetcIn.cfFormat == cfFileContents && (pformatetcIn.tymed & TYMED_ISTREAM) != 0)
            {
                int idx = pformatetcIn.lindex;
                if (idx < 0 || idx >= offer.Items.Length) return DV_E_LINDEX;
                var item = offer.Items[idx];
                var managed = new DeferredBulkOleStream(item.Name, item.Size, () => openStreamAsync(idx, ct));
                nint streamPtr = GetComInterfacePointer(managed, IID_IStream);
                pmedium = new STGMEDIUM { tymed = TYMED_ISTREAM, unionmember = streamPtr, pUnkForRelease = nint.Zero };
                return S_OK;
            }

            return DV_E_FORMATETC;
        }

        public int GetDataHere(in FORMATETC pformatetc, ref STGMEDIUM pmedium) => E_NOTIMPL;
        public int GetCanonicalFormatEtc(in FORMATETC pformatectIn, out FORMATETC pformatetcOut)
        {
            pformatetcOut = pformatectIn;
            pformatetcOut.ptd = nint.Zero;
            return 0x00040130; // DATA_S_SAMEFORMATETC
        }
        public int SetData(in FORMATETC pformatetc, in STGMEDIUM pmedium, int fRelease) => E_NOTIMPL;

        public int EnumFormatEtc(uint dwDirection, out nint ppenumFormatEtc)
        {
            ppenumFormatEtc = nint.Zero;
            if (dwDirection != DATADIR_GET) return E_NOTIMPL;
            var formatList = new List<FORMATETC>(3);
            if (allowHdrop)
                formatList.Add(new FORMATETC { cfFormat = (ushort)CF_HDROP, dwAspect = DVASPECT_CONTENT, lindex = -1, tymed = TYMED_HGLOBAL });
            if (!hasDirectories)
            {
                formatList.Add(new FORMATETC { cfFormat = cfDescriptorW, dwAspect = DVASPECT_CONTENT, lindex = -1, tymed = TYMED_HGLOBAL });
                formatList.Add(new FORMATETC { cfFormat = cfFileContents, dwAspect = DVASPECT_CONTENT, lindex = -1, tymed = TYMED_ISTREAM });
            }
            var enumerator = new StaticFormatEtcEnumerator(formatList.ToArray(), 0);
            ppenumFormatEtc = GetComInterfacePointer(enumerator, IID_IEnumFORMATETC);
            return S_OK;
        }

        public int DAdvise(in FORMATETC pformatetc, uint advf, nint pAdvSink, out uint pdwConnection) { pdwConnection = 0; return unchecked((int)0x80040003); }
        public int DUnadvise(uint dwConnection) => unchecked((int)0x80040003);
        public int EnumDAdvise(out nint ppenumAdvise) { ppenumAdvise = nint.Zero; return unchecked((int)0x80040003); }
    }

    [GeneratedComClass]
    internal sealed partial class StaticFormatEtcEnumerator(FORMATETC[] items, int index) : IOleEnumFormatEtc
    {
        public unsafe int Next(uint celt, FORMATETC* rgelt, uint* pceltFetched)
        {
            if (rgelt == null || (celt > 1 && pceltFetched == null))
                return E_INVALIDARG;
            uint fetched = 0;
            while (fetched < celt && index < items.Length)
                rgelt[fetched++] = items[index++];
            if (pceltFetched != null) *pceltFetched = fetched;
            return fetched == celt ? S_OK : S_FALSE;
        }

        public int Skip(uint celt)
        {
            index = Math.Min(items.Length, index + (int)celt);
            return index < items.Length ? S_OK : S_FALSE;
        }

        public int Reset() { index = 0; return S_OK; }

        public int Clone(out nint ppenum)
        {
            var copy = new StaticFormatEtcEnumerator(items, index);
            ppenum = GetComInterfacePointer(copy, IID_IEnumFORMATETC);
            return S_OK;
        }
    }

    [GeneratedComClass]
    internal sealed partial class DeferredBulkOleStream(string name, long size, Func<Task<Stream>> opener) : IOleStream
    {
        private readonly Lock gate = new();
        private Stream? inner;

        ~DeferredBulkOleStream()
        {
            try { inner?.Dispose(); } catch { }
        }

        private Stream EnsureOpen()
        {
            lock (gate)
            {
                inner ??= opener().GetAwaiter().GetResult();
                return inner;
            }
        }

        public unsafe int Read(byte* pv, uint cb, uint* pcbRead)
        {
            if (pv == null) return E_INVALIDARG;
            try
            {
                var stream = EnsureOpen();
                int read = stream.Read(new Span<byte>(pv, checked((int)cb)));
                if (pcbRead != null) *pcbRead = (uint)read;
                if (read == 0)
                {
                    lock (gate)
                    {
                        inner?.Dispose();
                        inner = null;
                    }
                    return S_FALSE;
                }
                return S_OK;
            }
            catch
            {
                if (pcbRead != null) *pcbRead = 0;
                return unchecked((int)0x80004005); // E_FAIL
            }
        }

        public unsafe int Write(byte* pv, uint cb, uint* pcbWritten) => STG_E_INVALIDFUNCTION;

        public unsafe int Seek(long dlibMove, uint dwOrigin, ulong* plibNewPosition)
        {
            try
            {
                var stream = EnsureOpen();
                var origin = dwOrigin switch
                {
                    0 => SeekOrigin.Begin,
                    1 => SeekOrigin.Current,
                    2 => SeekOrigin.End,
                    _ => SeekOrigin.Begin
                };
                long pos = stream.CanSeek ? stream.Seek(dlibMove, origin) : stream.Position;
                if (plibNewPosition != null) *plibNewPosition = (ulong)Math.Max(0, pos);
                return S_OK;
            }
            catch
            {
                return STG_E_INVALIDFUNCTION;
            }
        }

        public int SetSize(ulong libNewSize) => STG_E_INVALIDFUNCTION;

        public unsafe int CopyTo(nint pstm, ulong cb, ulong* pcbRead, ulong* pcbWritten)
        {
            if (pstm == nint.Zero) return E_INVALIDARG;
            try
            {
                if (Com.GetOrCreateObjectForComInstance(pstm, CreateObjectFlags.None) is not IOleSequentialStream dst)
                    return E_NOINTERFACE;
                var stream = EnsureOpen();
                byte[] buf = new byte[64 * 1024];
                ulong totalRead = 0;
                ulong totalWritten = 0;
                ulong remaining = cb;
                while (remaining > 0)
                {
                    int toRead = (int)Math.Min((ulong)buf.Length, remaining);
                    int n = stream.Read(buf, 0, toRead);
                    if (n <= 0) break;
                    totalRead += (ulong)n;
                    remaining -= (ulong)n;
                    fixed (byte* ptr = buf)
                    {
                        uint written = 0;
                        int hr = dst.Write(ptr, (uint)n, &written);
                        totalWritten += written;
                        if (hr < 0)
                        {
                            if (pcbRead != null) *pcbRead = totalRead;
                            if (pcbWritten != null) *pcbWritten = totalWritten;
                            return hr;
                        }
                    }
                }
                if (pcbRead != null) *pcbRead = totalRead;
                if (pcbWritten != null) *pcbWritten = totalWritten;
                return S_OK;
            }
            catch
            {
                return unchecked((int)0x80004005); // E_FAIL
            }
        }
        public int Commit(uint grfCommitFlags) => S_OK;
        public int Revert() => E_NOTIMPL;
        public int LockRegion(ulong libOffset, ulong cb, uint dwLockType) => STG_E_INVALIDFUNCTION;
        public int UnlockRegion(ulong libOffset, ulong cb, uint dwLockType) => STG_E_INVALIDFUNCTION;

        public unsafe int Stat(STATSTG* pstatstg, uint grfStatFlag)
        {
            if (pstatstg == null) return E_INVALIDARG;
            *pstatstg = default;
            pstatstg->type = 2; // STGTY_STREAM
            pstatstg->cbSize = (ulong)Math.Max(0, size);
            if ((grfStatFlag & 1) == 0) // STATFLAG_NONAME not set
                pstatstg->pwcsName = Marshal.StringToCoTaskMemUni(name);
            return S_OK;
        }

        public int Clone(out nint ppstm) { ppstm = nint.Zero; return E_NOTIMPL; }
    }

    private static WIN32_FILETIME ToWin32FileTime(long unixMs)
    {
        long clamped = Math.Clamp(unixMs, -11_644_473_600_000L, 253_402_300_799_000L);
        ulong ft = (ulong)DateTimeOffset.FromUnixTimeMilliseconds(clamped).ToFileTime();
        return new WIN32_FILETIME
        {
            dwLowDateTime = (uint)(ft & 0xFFFFFFFFu),
            dwHighDateTime = (uint)(ft >> 32)
        };
    }

    /// <summary>
    /// Runs an in-process Win32 COM ABI &amp; OLE registration self-check (used by BackThread.Tests on Windows)
    /// verifying exact x64 struct layouts, QueryInterface pointers, IDataObject / IEnumFORMATETC / IStream /
    /// ISequentialStream / IDataObjectAsyncCapability, and RegisterDragDrop on a real Win32 STA HWND.
    /// </summary>
    internal static unsafe void VerifyComInteropSelfCheck(byte[] sampleBytes)
    {
        if (sizeof(FORMATETC) != 32) throw new InvalidOperationException($"FORMATETC size {sizeof(FORMATETC)} != 32");
        if (sizeof(STGMEDIUM) != 24) throw new InvalidOperationException($"STGMEDIUM size {sizeof(STGMEDIUM)} != 24");
        if (sizeof(STATSTG) != 80) throw new InvalidOperationException($"STATSTG size {sizeof(STATSTG)} != 80");
        if (sizeof(FILEDESCRIPTORW) != 592) throw new InvalidOperationException($"FILEDESCRIPTORW size {sizeof(FILEDESCRIPTORW)} != 592");

        Exception? staError = null;
        var t = new Thread(() =>
        {
            int hrInit = OleInitialize(nint.Zero);
            if (hrInit < 0)
            {
                staError = new InvalidOperationException($"OleInitialize failed: 0x{hrInit:X8}");
                return;
            }
            try
            {
                // 1. Verify VirtualFileDataObject COM QI, QueryGetData(lindex=-1), EnumFormatEtc, FILEDESCRIPTORW, IStream & IAsyncOperation
                var offer = new BulkDragOfferManifest(
                    "selfcheck1", "src", "dst", "127.0.0.1", 23454, new string('a', 64), "speculative", sampleBytes.Length,
                    [new BulkDragItemManifest(0, "việt-test.bin", false, sampleBytes.Length, 0)]);

                bool asyncEndedFired = false;
                var dataObj = new VirtualFileDataObject(
                    offer,
                    (_, _) => Task.FromResult<Stream>(new MemoryStream(sampleBytes, writable: false)),
                    null,
                    CancellationToken.None,
                    onAsyncEnded: (_, _) => asyncEndedFired = true);

                nint dataPtr = GetComInterfacePointer(dataObj, IID_IDataObject);
                try
                {
                    // Verify IDataObjectAsyncCapability QI & lifecycle
                    int hrAsyncQi = Marshal.QueryInterface(dataPtr, in IID_IDataObjectAsyncCapability, out nint asyncPtr);
                    if (hrAsyncQi < 0 || asyncPtr == nint.Zero)
                        throw new InvalidOperationException($"QI(IDataObjectAsyncCapability) failed: 0x{hrAsyncQi:X8}");
                    try
                    {
                        var asyncCap = (IDataObjectAsyncCapability)Com.GetOrCreateObjectForComInstance(asyncPtr, CreateObjectFlags.None);
                        if (asyncCap.GetAsyncMode(out int isAsync) != S_OK || isAsync != 1)
                            throw new InvalidOperationException("GetAsyncMode did not return TRUE (1).");
                        if (asyncCap.StartOperation(nint.Zero) != S_OK || asyncCap.InOperation(out int inOp) != S_OK || inOp != 1)
                            throw new InvalidOperationException("StartOperation/InOperation failed.");
                        if (asyncCap.EndOperation(S_OK, nint.Zero, DROPEFFECT_COPY) != S_OK || !asyncEndedFired)
                            throw new InvalidOperationException("EndOperation did not fire completion callback.");
                        if (asyncCap.InOperation(out int afterOp) != S_OK || afterOp != 0)
                            throw new InvalidOperationException("InOperation remained non-zero after EndOperation.");
                    }
                    finally { Marshal.Release(asyncPtr); }

                    var comData = (IOleDataObject)Com.GetOrCreateObjectForComInstance(dataPtr, CreateObjectFlags.None);
                    ushort cfDesc = (ushort)RegisterClipboardFormatW("FileGroupDescriptorW");
                    ushort cfContents = (ushort)RegisterClipboardFormatW("FileContents");

                    // QueryGetData(CFSTR_FILECONTENTS, lindex=-1) MUST succeed for Explorer capability probing
                    var probeContents = new FORMATETC { cfFormat = cfContents, dwAspect = DVASPECT_CONTENT, lindex = -1, tymed = TYMED_ISTREAM };
                    if (comData.QueryGetData(in probeContents) != S_OK)
                        throw new InvalidOperationException("QueryGetData(CFSTR_FILECONTENTS, lindex=-1) failed.");

                    // EnumFormatEtc returns a real IEnumFORMATETC* pointer
                    if (comData.EnumFormatEtc(DATADIR_GET, out nint enumPtr) != S_OK || enumPtr == nint.Zero)
                        throw new InvalidOperationException("EnumFormatEtc failed.");
                    try
                    {
                        var enumerator = (IOleEnumFormatEtc)Com.GetOrCreateObjectForComInstance(enumPtr, CreateObjectFlags.None);
                        FORMATETC* fetched = stackalloc FORMATETC[2];
                        uint count = 0;
                        if (enumerator.Next(2, fetched, &count) != S_OK || count != 2)
                            throw new InvalidOperationException($"IEnumFORMATETC.Next returned count={count}");
                        if (enumerator.Reset() != S_OK || enumerator.Clone(out nint clonePtr) != S_OK || clonePtr == nint.Zero)
                            throw new InvalidOperationException("IEnumFORMATETC.Reset/Clone failed.");
                        Marshal.Release(clonePtr);
                    }
                    finally { Marshal.Release(enumPtr); }

                    // GetData(CFSTR_FILEDESCRIPTORW)
                    var descFmt = new FORMATETC { cfFormat = cfDesc, dwAspect = DVASPECT_CONTENT, lindex = -1, tymed = TYMED_HGLOBAL };
                    if (comData.GetData(in descFmt, out var descMed) != S_OK || descMed.unionmember == nint.Zero)
                        throw new InvalidOperationException("GetData(CFSTR_FILEDESCRIPTORW) failed.");
                    try
                    {
                        byte* p = (byte*)GlobalLock(descMed.unionmember);
                        try
                        {
                            uint cItems = *(uint*)p;
                            if (cItems != 1) throw new InvalidOperationException($"Expected cItems=1, got {cItems}");
                            var fd = *(FILEDESCRIPTORW*)(p + 4);
                            string gotName = new string(fd.cFileName);
                            if (gotName != "việt-test.bin") throw new InvalidOperationException($"Unexpected descriptor filename '{gotName}'");
                            if (fd.nFileSizeLow != (uint)sampleBytes.Length) throw new InvalidOperationException("Unexpected descriptor size.");
                        }
                        finally { GlobalUnlock(descMed.unionmember); }
                    }
                    finally { ReleaseStgMedium(ref descMed); }

                    // GetData(CFSTR_FILECONTENTS, lindex=0) returns real IStream* supporting BOTH IStream & ISequentialStream
                    var contentFmt = new FORMATETC { cfFormat = cfContents, dwAspect = DVASPECT_CONTENT, lindex = 0, tymed = TYMED_ISTREAM };
                    if (comData.GetData(in contentFmt, out var contentMed) != S_OK || contentMed.unionmember == nint.Zero)
                        throw new InvalidOperationException("GetData(CFSTR_FILECONTENTS) failed.");
                    try
                    {
                        int hrSeq = Marshal.QueryInterface(contentMed.unionmember, in IID_ISequentialStream, out nint seqPtr);
                        if (hrSeq < 0 || seqPtr == nint.Zero)
                            throw new InvalidOperationException($"QI(ISequentialStream) failed: 0x{hrSeq:X8}");
                        Marshal.Release(seqPtr);

                        var stm = (IOleStream)Com.GetOrCreateObjectForComInstance(contentMed.unionmember, CreateObjectFlags.None);
                        STATSTG st = default;
                        if (stm.Stat(&st, 1) != S_OK || st.cbSize != (ulong)sampleBytes.Length)
                            throw new InvalidOperationException("IStream.Stat size mismatch.");
                        byte[] readBuf = new byte[sampleBytes.Length];
                        uint nRead = 0;
                        fixed (byte* rptr = readBuf)
                        {
                            if (stm.Read(rptr, (uint)readBuf.Length, &nRead) != S_OK || nRead != (uint)sampleBytes.Length)
                                throw new InvalidOperationException($"IStream.Read failed (nRead={nRead}).");
                        }
                        if (!readBuf.SequenceEqual(sampleBytes))
                            throw new InvalidOperationException("IStream.Read bytes mismatch.");
                    }
                    finally { ReleaseStgMedium(ref contentMed); }
                }
                finally { Marshal.Release(dataPtr); }

                // 1b. Verify speculative mode with materializeDirectoryAsync exposes CF_HDROP + virtual formats (for Chrome/Discord)
                string stagedSample = Path.Combine(Path.GetTempPath(), $"bt-selfcheck-{Guid.NewGuid():N}.bin");
                File.WriteAllBytes(stagedSample, sampleBytes);
                try
                {
                    var specDataObj = new VirtualFileDataObject(
                        offer,
                        (_, _) => Task.FromResult<Stream>(new MemoryStream(sampleBytes, writable: false)),
                        (_, _) => Task.FromResult(stagedSample),
                        CancellationToken.None);
                    nint specPtr = GetComInterfacePointer(specDataObj, IID_IDataObject);
                    try
                    {
                        var specCom = (IOleDataObject)Com.GetOrCreateObjectForComInstance(specPtr, CreateObjectFlags.None);
                        var hdropFmt = new FORMATETC { cfFormat = (ushort)CF_HDROP, dwAspect = DVASPECT_CONTENT, lindex = -1, tymed = TYMED_HGLOBAL };
                        if (specCom.QueryGetData(in hdropFmt) != S_OK)
                            throw new InvalidOperationException("Speculative QueryGetData(CF_HDROP) failed.");
                        if (specCom.EnumFormatEtc(DATADIR_GET, out nint enum3Ptr) != S_OK || enum3Ptr == nint.Zero)
                            throw new InvalidOperationException("Speculative EnumFormatEtc failed.");
                        try
                        {
                            var enum3 = (IOleEnumFormatEtc)Com.GetOrCreateObjectForComInstance(enum3Ptr, CreateObjectFlags.None);
                            FORMATETC* f3 = stackalloc FORMATETC[3];
                            uint c3 = 0;
                            if (enum3.Next(3, f3, &c3) != S_OK || c3 != 3)
                                throw new InvalidOperationException($"Speculative EnumFormatEtc expected 3 formats, got {c3}");
                        }
                        finally { Marshal.Release(enum3Ptr); }

                        if (specCom.GetData(in hdropFmt, out var hdropMed) != S_OK || hdropMed.unionmember == nint.Zero)
                            throw new InvalidOperationException("Speculative GetData(CF_HDROP) failed.");
                        try
                        {
                            uint cnt = DragQueryFileW(hdropMed.unionmember, 0xFFFFFFFFu, null, 0);
                            if (cnt != 1) throw new InvalidOperationException($"Expected 1 CF_HDROP path, got {cnt}");
                            char[] pbuf = new char[512];
                            fixed (char* pp = pbuf)
                            {
                                uint plen = DragQueryFileW(hdropMed.unionmember, 0, pp, 512);
                                string got = new string(pp, 0, (int)plen);
                                if (!string.Equals(got, stagedSample, StringComparison.Ordinal))
                                    throw new InvalidOperationException($"CF_HDROP path mismatch: '{got}' != '{stagedSample}'");
                            }
                        }
                        finally { ReleaseStgMedium(ref hdropMed); }
                    }
                    finally { Marshal.Release(specPtr); }

                    // 1c. Promise mode (> 25 MiB regular file) must NOT expose CF_HDROP
                    var promiseOffer = offer with { Mode = "promise" };
                    var promiseDataObj = new VirtualFileDataObject(
                        promiseOffer,
                        (_, _) => Task.FromResult<Stream>(new MemoryStream(sampleBytes, writable: false)),
                        (_, _) => Task.FromResult(stagedSample),
                        CancellationToken.None);
                    nint promisePtr = GetComInterfacePointer(promiseDataObj, IID_IDataObject);
                    try
                    {
                        var promiseCom = (IOleDataObject)Com.GetOrCreateObjectForComInstance(promisePtr, CreateObjectFlags.None);
                        var hdropFmt = new FORMATETC { cfFormat = (ushort)CF_HDROP, dwAspect = DVASPECT_CONTENT, lindex = -1, tymed = TYMED_HGLOBAL };
                        if (promiseCom.QueryGetData(in hdropFmt) == S_OK)
                            throw new InvalidOperationException("Promise mode unexpectedly exposed CF_HDROP.");
                    }
                    finally { Marshal.Release(promisePtr); }
                }
                finally
                {
                    try { File.Delete(stagedSample); } catch { }
                }

                // 2. Verify RegisterDragDrop + RevokeDragDrop on a real Win32 HWND with QI'd IDropTarget*
                string cls = "BackThreadSelfCheck_" + Guid.NewGuid().ToString("N")[..8];
                nint hInst = GetModuleHandleW(null);
                delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint> wndProc = &EdgeWndProc;
                var wc = new WNDCLASSEXW { cbSize = (uint)sizeof(WNDCLASSEXW), lpfnWndProc = (nint)wndProc, hInstance = hInst };
                fixed (char* cp = cls)
                {
                    wc.lpszClassName = (nint)cp;
                    if (RegisterClassExW(in wc) == 0)
                        throw new InvalidOperationException("RegisterClassExW failed in self-check.");
                }
                try
                {
                    nint hwnd = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, cls, "SelfCheck", WS_POPUP,
                        0, 0, 2, 2, nint.Zero, nint.Zero, hInst, nint.Zero);
                    if (hwnd == nint.Zero)
                        throw new InvalidOperationException("CreateWindowExW failed in self-check.");
                    try
                    {
                        var dropTarget = new EdgeDropTarget(ScreenEdge.Right, (_, _, _, _) => { });
                        nint targetPtr = GetComInterfacePointer(dropTarget, IID_IDropTarget);
                        try
                        {
                            int hrReg = RegisterDragDrop(hwnd, targetPtr);
                            if (hrReg < 0)
                                throw new InvalidOperationException($"RegisterDragDrop failed: 0x{hrReg:X8}");
                            int hrRev = RevokeDragDrop(hwnd);
                            if (hrRev < 0)
                                throw new InvalidOperationException($"RevokeDragDrop failed: 0x{hrRev:X8}");
                        }
                        finally { Marshal.Release(targetPtr); }
                    }
                    finally { DestroyWindow(hwnd); }
                }
                finally { UnregisterClassW(cls, hInst); }
            }
            catch (Exception ex)
            {
                staError = ex;
            }
            finally
            {
                OleUninitialize();
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (staError is not null)
            throw new InvalidOperationException("Win32 COM self-check failed: " + staError.Message, staError);
    }

    // ==================== Win32 / OLE Structs & LibraryImports ====================

    [StructLayout(LayoutKind.Sequential)]
    internal struct WIN32_FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FORMATETC
    {
        public ushort cfFormat;
        public nint ptd;
        public uint dwAspect;
        public int lindex;
        public uint tymed;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct STGMEDIUM
    {
        public uint tymed;
        public nint unionmember;
        public nint pUnkForRelease;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct STATSTG
    {
        public nint pwcsName;
        public uint type;
        public ulong cbSize;
        public WIN32_FILETIME mtime;
        public WIN32_FILETIME ctime;
        public WIN32_FILETIME atime;
        public uint grfMode;
        public uint grfLocksSupported;
        public Guid clsid;
        public uint grfStateBits;
        public uint reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal unsafe struct FILEDESCRIPTORW
    {
        public uint dwFlags;
        public Guid clsid;
        public int sizel_cx;
        public int sizel_cy;
        public int pointl_x;
        public int pointl_y;
        public uint dwFileAttributes;
        public WIN32_FILETIME ftCreationTime;
        public WIN32_FILETIME ftLastAccessTime;
        public WIN32_FILETIME ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public fixed char cFileName[260];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public nint hwnd; public uint message; public nint wParam; public nint lParam; public uint time; public POINT pt; public uint lPrivate; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public nint lpszMenuName;
        public nint lpszClassName;
        public nint hIconSm;
    }

    [LibraryImport("ole32.dll")]
    private static partial int OleInitialize(nint pvReserved);

    [LibraryImport("ole32.dll")]
    private static partial void OleUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int RegisterDragDrop(nint hwnd, nint pDropTarget);

    [LibraryImport("ole32.dll")]
    private static partial int RevokeDragDrop(nint hwnd);

    [LibraryImport("ole32.dll")]
    private static partial int DoDragDrop(nint pDataObj, nint pDropSource, uint dwOKEffects, out uint pdwEffect);

    [LibraryImport("ole32.dll")]
    private static partial void ReleaseStgMedium(ref STGMEDIUM pmedium);

    [LibraryImport("shell32.dll", EntryPoint = "DragQueryFileW")]
    private static unsafe partial uint DragQueryFileW(nint hDrop, uint iFile, char* lpszFile, uint cch);

    [LibraryImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterClipboardFormatW(string lpszFormat);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalLock(nint hMem);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(nint hMem);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? moduleName);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll", EntryPoint = "RegisterClassExW", SetLastError = true)]
    private static partial ushort RegisterClassExW(in WNDCLASSEXW lpwcx);

    [LibraryImport("user32.dll", EntryPoint = "UnregisterClassW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnregisterClassW(string lpClassName, nint hInstance);

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static partial nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);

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
}
