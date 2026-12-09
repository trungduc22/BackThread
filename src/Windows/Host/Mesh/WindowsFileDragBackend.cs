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
    private const int EdgeThicknessPx = 2;

    private static readonly StrategyBasedComWrappers Com = new();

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
            int hrInit = OleInitialize(nint.Zero);
            if (hrInit < 0)
            {
                Log?.Invoke($"OleInitialize failed for virtual drag session (0x{hrInit:X8})");
                return;
            }
            try
            {
                var dataObject = new VirtualFileDataObject(offer, openItemStreamAsync, materializeDirectoryAsync, ct);
                var dropSource = new VirtualDropSource(ct);
                nint dataPtr = Com.GetOrCreateComInterfaceForObject(dataObject, CreateComInterfaceFlags.None);
                nint sourcePtr = Com.GetOrCreateComInterfaceForObject(dropSource, CreateComInterfaceFlags.None);
                try
                {
                    int hr = DoDragDrop(dataPtr, sourcePtr, DROPEFFECT_COPY, out uint effect);
                    onCompleted?.Invoke(hr == DRAGDROP_S_DROP && (effect & DROPEFFECT_COPY) != 0 ? "dropped" : "cancelled");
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
                ScreenEdge.Left => (0, 24, EdgeThicknessPx, Math.Max(64, metrics.Height - 48)),
                ScreenEdge.Right => (Math.Max(0, metrics.Width - EdgeThicknessPx), 24, EdgeThicknessPx, Math.Max(64, metrics.Height - 48)),
                ScreenEdge.Top => (24, 0, Math.Max(64, metrics.Width - 48), EdgeThicknessPx),
                ScreenEdge.Bottom => (24, Math.Max(0, metrics.Height - EdgeThicknessPx), Math.Max(64, metrics.Width - 48), EdgeThicknessPx),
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
            nint targetPtr = Com.GetOrCreateComInterfaceForObject(target, CreateComInterfaceFlags.None);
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

    [GeneratedComInterface, Guid("0000000C-0000-0000-C000-000000000046")]
    internal partial interface IOleStream
    {
        [PreserveSig] unsafe int Read(byte* pv, uint cb, uint* pcbRead);
        [PreserveSig] unsafe int Write(byte* pv, uint cb, uint* pcbWritten);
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
        private readonly bool hasDirectories;
        private int asyncMode = 1; // VARIANT_TRUE (-1 or non-zero)
        private int inAsyncOp;

        public VirtualFileDataObject(
            BulkDragOfferManifest offer,
            Func<int, CancellationToken, Task<Stream>> openStreamAsync,
            Func<int, CancellationToken, Task<string>>? materializeDirectoryAsync,
            CancellationToken ct)
        {
            this.offer = offer;
            this.openStreamAsync = openStreamAsync;
            this.materializeDirectoryAsync = materializeDirectoryAsync;
            this.ct = ct;
            this.hasDirectories = offer.Items.Any(i => i.IsDirectory);
        }

        public int SetAsyncMode(int fDoOpAsync) { asyncMode = fDoOpAsync != 0 ? -1 : 0; return S_OK; }
        public int GetAsyncMode(out int pfIsOpAsync) { pfIsOpAsync = asyncMode != 0 ? -1 : 0; return S_OK; }
        public int StartOperation(nint pbcReserved) { Interlocked.Exchange(ref inAsyncOp, -1); return S_OK; }
        public int InOperation(out int pfInAsyncOp) { pfInAsyncOp = Volatile.Read(ref inAsyncOp); return S_OK; }
        public int EndOperation(int hResult, nint pbcReserved, uint dwEffects) { Interlocked.Exchange(ref inAsyncOp, 0); return S_OK; }

        public int QueryGetData(in FORMATETC pformatetc)
        {
            if (pformatetc.dwAspect != DVASPECT_CONTENT) return DV_E_FORMATETC;
            if (hasDirectories && materializeDirectoryAsync is not null &&
                pformatetc.cfFormat == CF_HDROP && (pformatetc.tymed & TYMED_HGLOBAL) != 0)
                return S_OK;
            if (!hasDirectories && pformatetc.cfFormat == cfDescriptorW && (pformatetc.tymed & TYMED_HGLOBAL) != 0)
                return S_OK;
            if (!hasDirectories && pformatetc.cfFormat == cfFileContents && (pformatetc.tymed & TYMED_ISTREAM) != 0 &&
                pformatetc.lindex >= 0 && pformatetc.lindex < offer.Items.Length)
                return S_OK;
            return DV_E_FORMATETC;
        }

        public unsafe int GetData(in FORMATETC pformatetcIn, out STGMEDIUM pmedium)
        {
            pmedium = default;
            if (hasDirectories && materializeDirectoryAsync is not null &&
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
                            ftLastWriteTime = (ulong)DateTimeOffset.FromUnixTimeMilliseconds(item.ModifiedUnixMs).ToFileTime()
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
                nint streamPtr = Com.GetOrCreateComInterfaceForObject(managed, CreateComInterfaceFlags.None);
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
            var formats = hasDirectories && materializeDirectoryAsync is not null
                ? new FORMATETC[]
                {
                    new() { cfFormat = (ushort)CF_HDROP, dwAspect = DVASPECT_CONTENT, lindex = -1, tymed = TYMED_HGLOBAL }
                }
                : new FORMATETC[]
                {
                    new() { cfFormat = cfDescriptorW, dwAspect = DVASPECT_CONTENT, lindex = -1, tymed = TYMED_HGLOBAL },
                    new() { cfFormat = cfFileContents, dwAspect = DVASPECT_CONTENT, lindex = -1, tymed = TYMED_ISTREAM }
                };
            var enumerator = new StaticFormatEtcEnumerator(formats, 0);
            ppenumFormatEtc = Com.GetOrCreateComInterfaceForObject(enumerator, CreateComInterfaceFlags.None);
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
            ppenum = Com.GetOrCreateComInterfaceForObject(copy, CreateComInterfaceFlags.None);
            return S_OK;
        }
    }

    [GeneratedComClass]
    internal sealed partial class DeferredBulkOleStream(string name, long size, Func<Task<Stream>> opener) : IOleStream
    {
        private readonly Lock gate = new();
        private Stream? inner;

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
        public unsafe int CopyTo(nint pstm, ulong cb, ulong* pcbRead, ulong* pcbWritten) => E_NOTIMPL;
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

    // ==================== Win32 / OLE Structs & LibraryImports ====================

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
        public ulong mtime;
        public ulong ctime;
        public ulong atime;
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
        public ulong ftCreationTime;
        public ulong ftLastAccessTime;
        public ulong ftLastWriteTime;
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
