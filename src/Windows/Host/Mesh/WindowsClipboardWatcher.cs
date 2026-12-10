using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace BackThread.Host.Mesh;

/// <summary>
/// Lightweight, Native AOT-safe Windows clipboard watcher using a dedicated <c>HWND_MESSAGE</c>
/// listener (<c>AddClipboardFormatListener</c> + <c>WM_CLIPBOARDUPDATE</c>).
/// Zero polling and zero <c>System.Drawing</c> dependency.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsClipboardWatcher : IDisposable
{
    public const int MaxTextBytes = 256 * 1024;
    public const int MaxImageBytes = 10 * 1024 * 1024;

    private const uint CF_UNICODETEXT = 13;
    private const uint CF_DIB = 8;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint WM_CLIPBOARDUPDATE = 0x031D;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_QUIT = 0x0012;
    private static readonly nint HWND_MESSAGE = new(-3);

    private readonly Lock writeGate = new();
    private Thread? thread;
    private nint hwnd;
    private uint threadId;
    private uint pngFormatId;
    private volatile bool running;
    private volatile bool disposed;
    private long suppressUntilTickMs;

    public event Action<string?, byte[]?>? ClipboardChanged;
    public event Action<string>? Log;

    public void Start()
    {
        if (disposed || running || !OperatingSystem.IsWindows())
            return;

        running = true;
        using var ready = new ManualResetEventSlim(false);
        thread = new Thread(() => RunMessageLoop(ready))
        {
            IsBackground = true,
            Name = "BackThread.ClipboardWatcher"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait(TimeSpan.FromSeconds(2));
    }

    public void Stop()
    {
        if (!running)
            return;
        running = false;
        nint h = Volatile.Read(ref hwnd);
        if (h != 0)
            PostMessageW(h, WM_CLOSE, 0, 0);
        uint tid = Volatile.Read(ref threadId);
        if (tid != 0)
            PostThreadMessageW(tid, WM_QUIT, 0, 0);
        if (thread is { IsAlive: true } t && t != Thread.CurrentThread)
            t.Join(TimeSpan.FromSeconds(2));
        thread = null;
        Volatile.Write(ref hwnd, 0);
    }

    public bool WriteText(string text)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        lock (writeGate)
        {
            Volatile.Write(ref suppressUntilTickMs, Environment.TickCount64 + 450);
            if (!TryOpenClipboardWithRetry())
                return false;
            try
            {
                EmptyClipboard();
                byte[] utf16 = Encoding.Unicode.GetBytes(text + "\0");
                nint hMem = GlobalAlloc(GMEM_MOVEABLE, (nuint)utf16.Length);
                if (hMem == 0)
                    return false;
                nint ptr = GlobalLock(hMem);
                if (ptr == 0)
                {
                    GlobalFree(hMem);
                    return false;
                }
                try
                {
                    Marshal.Copy(utf16, 0, ptr, utf16.Length);
                }
                finally
                {
                    GlobalUnlock(hMem);
                }
                if (SetClipboardData(CF_UNICODETEXT, hMem) == 0)
                {
                    GlobalFree(hMem);
                    return false;
                }
                return true;
            }
            finally
            {
                CloseClipboard();
            }
        }
    }

    public bool WritePng(byte[] pngBytes)
    {
        if (!OperatingSystem.IsWindows() || pngBytes.Length == 0 || pngBytes.Length > MaxImageBytes)
            return false;

        lock (writeGate)
        {
            Volatile.Write(ref suppressUntilTickMs, Environment.TickCount64 + 450);
            uint fmt = pngFormatId != 0 ? pngFormatId : RegisterClipboardFormatW("PNG");
            pngFormatId = fmt;
            if (fmt == 0 || !TryOpenClipboardWithRetry())
                return false;
            try
            {
                EmptyClipboard();
                nint hMem = GlobalAlloc(GMEM_MOVEABLE, (nuint)pngBytes.Length);
                if (hMem == 0)
                    return false;
                nint ptr = GlobalLock(hMem);
                if (ptr == 0)
                {
                    GlobalFree(hMem);
                    return false;
                }
                try
                {
                    Marshal.Copy(pngBytes, 0, ptr, pngBytes.Length);
                }
                finally
                {
                    GlobalUnlock(hMem);
                }
                if (SetClipboardData(fmt, hMem) == 0)
                {
                    GlobalFree(hMem);
                    return false;
                }
                return true;
            }
            finally
            {
                CloseClipboard();
            }
        }
    }

    private void RunMessageLoop(ManualResetEventSlim ready)
    {
        threadId = GetCurrentThreadId();
        pngFormatId = RegisterClipboardFormatW("PNG");
        string className = "BackThreadClipboardMsg_" + Environment.ProcessId + "_" + Guid.NewGuid().ToString("N")[..6];

        WNDPROC proc = WndProc;
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc),
            hInstance = GetModuleHandleW(null),
            lpszClassName = className
        };

        ushort atom = RegisterClassExW(ref wc);
        if (atom != 0)
        {
            hwnd = CreateWindowExW(0, className, "BackThreadClipboardWatcher", 0, 0, 0, 0, 0, HWND_MESSAGE, 0, wc.hInstance, 0);
            if (hwnd != 0)
                _ = AddClipboardFormatListener(hwnd);
        }
        ready.Set();

        if (hwnd == 0)
        {
            if (atom != 0) UnregisterClassW(className, wc.hInstance);
            GC.KeepAlive(proc);
            return;
        }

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
            Log?.Invoke("Clipboard watcher stopped: " + ex.Message);
        }
        finally
        {
            RemoveClipboardFormatListener(hwnd);
            DestroyWindow(hwnd);
            UnregisterClassW(className, wc.hInstance);
            hwnd = 0;
            GC.KeepAlive(proc);
        }
    }

    private nint WndProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == WM_CLIPBOARDUPDATE)
        {
            if (Environment.TickCount64 >= Volatile.Read(ref suppressUntilTickMs))
                HandleClipboardUpdate();
            return 0;
        }
        if (msg == WM_CLOSE)
        {
            PostQuitMessage(0);
            return 0;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void HandleClipboardUpdate()
    {
        if (!TryOpenClipboardWithRetry())
            return;

        string? text = null;
        byte[]? png = null;
        try
        {
            if (IsClipboardFormatAvailable(CF_UNICODETEXT))
            {
                nint hText = GetClipboardData(CF_UNICODETEXT);
                if (hText != 0)
                {
                    nint ptr = GlobalLock(hText);
                    if (ptr != 0)
                    {
                        try
                        {
                            string? raw = Marshal.PtrToStringUni(ptr);
                            if (!string.IsNullOrEmpty(raw))
                            {
                                if (Encoding.UTF8.GetByteCount(raw) <= MaxTextBytes)
                                    text = raw;
                            }
                        }
                        finally
                        {
                            GlobalUnlock(hText);
                        }
                    }
                }
            }
            else
            {
                uint fmt = pngFormatId != 0 ? pngFormatId : RegisterClipboardFormatW("PNG");
                if (fmt != 0 && IsClipboardFormatAvailable(fmt))
                {
                    nint hPng = GetClipboardData(fmt);
                    if (hPng != 0)
                    {
                        nuint size = GlobalSize(hPng);
                        if (size > 8 && size <= (nuint)MaxImageBytes)
                        {
                            nint ptr = GlobalLock(hPng);
                            if (ptr != 0)
                            {
                                try
                                {
                                    byte[] buf = new byte[(int)size];
                                    Marshal.Copy(ptr, buf, 0, buf.Length);
                                    png = buf;
                                }
                                finally
                                {
                                    GlobalUnlock(hPng);
                                }
                            }
                        }
                    }
                }
                else if (IsClipboardFormatAvailable(CF_DIB))
                {
                    nint hDib = GetClipboardData(CF_DIB);
                    if (hDib != 0)
                    {
                        nuint size = GlobalSize(hDib);
                        if (size >= 40 && size <= (nuint)(MaxImageBytes * 4))
                        {
                            nint ptr = GlobalLock(hDib);
                            if (ptr != 0)
                            {
                                try
                                {
                                    byte[] dib = new byte[(int)size];
                                    Marshal.Copy(ptr, dib, 0, dib.Length);
                                    png = TryConvertDibToPng(dib);
                                    if (png is { Length: > MaxImageBytes })
                                        png = null;
                                }
                                finally
                                {
                                    GlobalUnlock(hDib);
                                }
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            CloseClipboard();
        }

        if (text is not null || png is not null)
            ClipboardChanged?.Invoke(text, png);
    }

    private static bool TryOpenClipboardWithRetry()
    {
        for (int i = 0; i < 4; i++)
        {
            if (OpenClipboard(0))
                return true;
            Thread.Sleep(15);
        }
        return false;
    }

    /// <summary>
    /// Converts uncompressed 24-bit or 32-bit Windows <c>CF_DIB</c> clipboard bitmaps into valid PNG
    /// without needing <c>System.Drawing</c>.
    /// </summary>
    internal static byte[]? TryConvertDibToPng(ReadOnlySpan<byte> dib)
    {
        if (dib.Length < 40) return null;
        int headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib[..4]);
        if (headerSize < 40 || dib.Length < headerSize) return null;

        int width = BinaryPrimitives.ReadInt32LittleEndian(dib.Slice(4, 4));
        int rawHeight = BinaryPrimitives.ReadInt32LittleEndian(dib.Slice(8, 4));
        ushort planes = BinaryPrimitives.ReadUInt16LittleEndian(dib.Slice(12, 2));
        ushort bpp = BinaryPrimitives.ReadUInt16LittleEndian(dib.Slice(14, 2));
        uint compression = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(16, 4));

        bool topDown = rawHeight < 0;
        int height = Math.Abs(rawHeight);
        if (planes != 1 || width <= 0 || height <= 0 || width > 4096 || height > 4096)
            return null;
        if (compression != 0 && !(compression == 3 && bpp == 32)) // BI_RGB or BI_BITFIELDS 32bpp
            return null;
        if (bpp != 24 && bpp != 32)
            return null;

        int pixelOffset = headerSize + (compression == 3 && headerSize == 40 ? 12 : 0);
        int srcStride = ((width * bpp + 31) / 32) * 4;
        if (dib.Length < pixelOffset + srcStride * height)
            return null;

        // Encode RGBA scanlines with PNG filter byte 0
        int rawRowLen = 1 + width * 4;
        byte[] scanlines = new byte[rawRowLen * height];
        for (int y = 0; y < height; y++)
        {
            int srcRow = topDown ? y : (height - 1 - y);
            int srcBase = pixelOffset + srcRow * srcStride;
            int dstBase = y * rawRowLen;
            scanlines[dstBase] = 0; // None filter
            for (int x = 0; x < width; x++)
            {
                int sp = srcBase + x * (bpp / 8);
                int dp = dstBase + 1 + x * 4;
                scanlines[dp + 0] = dib[sp + 2]; // R
                scanlines[dp + 1] = dib[sp + 1]; // G
                scanlines[dp + 2] = dib[sp + 0]; // B
                scanlines[dp + 3] = bpp == 32 ? dib[sp + 3] : (byte)255;
            }
        }

        using var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]); // PNG signature

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WritePngChunk(ms, "IHDR", ihdr);

        using var idatStream = new MemoryStream();
        using (var zlib = new ZLibStream(idatStream, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(scanlines);
        WritePngChunk(ms, "IDAT", idatStream.ToArray());
        WritePngChunk(ms, "IEND", ReadOnlySpan<byte>.Empty);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream dst, string chunkType, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        dst.Write(lenBuf);

        Span<byte> typeBytes = stackalloc byte[4];
        Encoding.ASCII.GetBytes(chunkType, typeBytes);
        dst.Write(typeBytes);
        if (!data.IsEmpty)
            dst.Write(data);

        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc32(crc, typeBytes);
        crc = UpdateCrc32(crc, data);
        crc ^= 0xFFFFFFFFu;
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, crc);
        dst.Write(lenBuf);
    }

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
        }
        return crc;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Stop();
    }

    private delegate nint WNDPROC(nint hWnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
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
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClassW(string lpClassName, nint hInstance);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(nint hWnd, uint Msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(uint idThread, uint Msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool AddClipboardFormatListener(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool RemoveClipboardFormatListener(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(nint hWndNewOwner);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll")]
    private static extern nint GetClipboardData(uint uFormat);

    [DllImport("user32.dll")]
    private static extern nint SetClipboardData(uint uFormat, nint hMem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll")]
    private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint hMem);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(nint hMem);

    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(nint hMem);
}
