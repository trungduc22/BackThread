using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace BackThread.Host.Companion;

/// <summary>
/// Captures hidden/occluded background windows (Discord, Terminal, Browser, Spotify) on Windows
/// using <c>PrintWindow(..., PW_RENDERFULLCONTENT)</c> without disturbing the foreground fullscreen app,
/// and forwards normalized touch/click/scroll events via <c>PostMessageW</c>.
/// </summary>
[SupportedOSPlatform("windows")]
public static class Win32WindowPortalCapture
{
    public const int DefaultMaxWidth = 1280;
    public const int DefaultMaxHeight = 720;
    public const int DefaultJpegQuality = 88;

    private const int GWL_EXSTYLE = -20;
    private const nint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const int HALFTONE = 4;
    private const uint SRCCOPY = 0x00CC0020;
    private const uint DIB_RGB_COLORS = 0;

    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const nuint MK_LBUTTON = 0x0001;
    private const nuint MK_RBUTTON = 0x0002;

    public static PortalWindowInfo[] ListCapturableWindows(int maxCount = 24)
    {
        if (!OperatingSystem.IsWindows())
            return [];

        nint fg = GetForegroundWindow();
        int selfPid = Environment.ProcessId;
        var result = new List<PortalWindowInfo>(maxCount);

        bool EnumProc(nint hwnd, nint lParam)
        {
            if (result.Count >= maxCount) return false;
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            if ((GetWindowLongPtrW(hwnd, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
            if (!GetWindowRect(hwnd, out var rect)) return true;
            int w = rect.Right - rect.Left;
            int h = rect.Bottom - rect.Top;
            if (w < 160 || h < 120) return true;

            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == (uint)selfPid) return true;

            string title = ForegroundWindowWatcher.ReadWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title)) return true;

            string procName = "";
            try
            {
                using var p = Process.GetProcessById((int)pid);
                procName = p.ProcessName;
            }
            catch { }

            result.Add(new PortalWindowInfo(
                WindowId: hwnd.ToInt64().ToString(CultureInfo.InvariantCulture),
                Handle: hwnd.ToInt64(),
                Title: title.Length > 96 ? title[..96] + "…" : title,
                ProcessName: procName,
                Width: w,
                Height: h,
                IsOccluded: hwnd != fg));
            return true;
        }

        EnumWindowsProc callback = EnumProc;
        _ = EnumWindows(callback, 0);
        GC.KeepAlive(callback);
        return result.ToArray();
    }

    public static byte[]? CapturePortalPacket(
        string windowId,
        ushort portalId,
        uint seq,
        bool forceKeyframe,
        ref ulong lastFingerprint,
        int maxWidth = DefaultMaxWidth,
        int maxHeight = DefaultMaxHeight,
        int jpegQuality = DefaultJpegQuality)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (!long.TryParse(windowId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long handleVal) || handleVal == 0)
            return null;

        nint hwnd = new(handleVal);
        if (!IsWindow(hwnd) || IsIconic(hwnd) || !GetWindowRect(hwnd, out var rect))
            return null;

        int srcW = rect.Right - rect.Left;
        int srcH = rect.Bottom - rect.Top;
        if (srcW < 64 || srcH < 64) return null;

        double scale = Math.Min(1.0, Math.Min((double)maxWidth / srcW, (double)maxHeight / srcH));
        int dstW = Math.Max(32, ((int)Math.Round(srcW * scale)) & ~1);
        int dstH = Math.Max(32, ((int)Math.Round(srcH * scale)) & ~1);

        nint screenDc = GetDC(0);
        if (screenDc == 0) return null;

        nint srcDc = 0, srcBmp = 0, oldSrcBmp = 0;
        nint dstDc = 0, dstBmp = 0, oldDstBmp = 0;
        try
        {
            srcDc = CreateCompatibleDC(screenDc);
            srcBmp = CreateCompatibleBitmap(screenDc, srcW, srcH);
            if (srcDc == 0 || srcBmp == 0) return null;
            oldSrcBmp = SelectObject(srcDc, srcBmp);

            // PW_RENDERFULLCONTENT captures hardware-accelerated / occluded background windows.
            if (!PrintWindow(hwnd, srcDc, PW_RENDERFULLCONTENT))
            {
                if (!PrintWindow(hwnd, srcDc, 0))
                    return null;
            }

            dstDc = CreateCompatibleDC(screenDc);
            if (dstDc == 0) return null;

            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = dstW,
                biHeight = -dstH, // Top-down BGRA32
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            dstBmp = CreateDIBSection(dstDc, ref bmi, DIB_RGB_COLORS, out nint pixelPtr, 0, 0);
            if (dstBmp == 0 || pixelPtr == 0) return null;
            oldDstBmp = SelectObject(dstDc, dstBmp);

            _ = SetStretchBltMode(dstDc, HALFTONE);
            _ = SetBrushOrgEx(dstDc, 0, 0, 0);
            _ = StretchBlt(dstDc, 0, 0, dstW, dstH, srcDc, 0, 0, srcW, srcH, SRCCOPY);

            int stride = dstW * 4;
            byte[] pixels = new byte[stride * dstH];
            Marshal.Copy(pixelPtr, pixels, 0, pixels.Length);

            ulong fp = Compute64PointHash(pixels, dstW, dstH, stride);
            if (!forceKeyframe && fp == lastFingerprint)
                return null;
            lastFingerprint = fp;

            byte[] jpeg = BaselineJpegEncoder.EncodeBgra32(pixels, dstW, dstH, stride, jpegQuality);
            ushort flags = (ushort)(1 | (forceKeyframe ? 2 : 0)); // BT_PORTAL_FLAG_JPEG | KEYFRAME
            return BuildPortalPacket(portalId, (ushort)dstW, (ushort)dstH, flags, seq, jpeg);
        }
        finally
        {
            if (oldDstBmp != 0 && dstDc != 0) SelectObject(dstDc, oldDstBmp);
            if (dstBmp != 0) DeleteObject(dstBmp);
            if (dstDc != 0) DeleteDC(dstDc);

            if (oldSrcBmp != 0 && srcDc != 0) SelectObject(srcDc, oldSrcBmp);
            if (srcBmp != 0) DeleteObject(srcBmp);
            if (srcDc != 0) DeleteDC(srcDc);

            ReleaseDC(0, screenDc);
        }
    }

    public static byte[] BuildPortalPacket(ushort portalId, ushort width, ushort height, ushort flags, uint seq, ReadOnlySpan<byte> jpegPayload)
    {
        byte[] packet = new byte[16 + jpegPayload.Length];
        packet[0] = (byte)'B';
        packet[1] = (byte)'T';
        packet[2] = (byte)'P';
        packet[3] = (byte)'1';
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4, 2), portalId);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6, 2), width);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(8, 2), height);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10, 2), flags);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(12, 4), seq);
        jpegPayload.CopyTo(packet.AsSpan(16));
        return packet;
    }

    public static bool DispatchTouchToWindow(PortalTouchRequest req)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (!long.TryParse(req.WindowId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long handleVal) || handleVal == 0)
            return false;

        nint hwnd = new(handleVal);
        if (!IsWindow(hwnd) || !GetClientRect(hwnd, out var rect))
            return false;

        int cw = Math.Max(1, rect.Right - rect.Left);
        int ch = Math.Max(1, rect.Bottom - rect.Top);
        int x = Math.Clamp((int)Math.Round(req.NormX * cw), 0, cw - 1);
        int y = Math.Clamp((int)Math.Round(req.NormY * ch), 0, ch - 1);
        nint lParam = (y << 16) | (x & 0xFFFF);

        switch (req.Kind.Trim().ToLowerInvariant())
        {
            case "tap":
                _ = PostMessageW(hwnd, WM_MOUSEMOVE, 0, lParam);
                _ = PostMessageW(hwnd, WM_LBUTTONDOWN, (nint)MK_LBUTTON, lParam);
                _ = PostMessageW(hwnd, WM_LBUTTONUP, 0, lParam);
                return true;

            case "right_click":
                _ = PostMessageW(hwnd, WM_MOUSEMOVE, 0, lParam);
                _ = PostMessageW(hwnd, WM_RBUTTONDOWN, (nint)MK_RBUTTON, lParam);
                _ = PostMessageW(hwnd, WM_RBUTTONUP, 0, lParam);
                return true;

            case "scroll":
            {
                var pt = new POINT { X = x, Y = y };
                _ = ClientToScreen(hwnd, ref pt);
                int wheelDelta = Math.Clamp((int)Math.Round(req.DeltaY * 120.0), -1200, 1200);
                nint wParam = ((nint)wheelDelta) << 16;
                nint screenLParam = (pt.Y << 16) | (pt.X & 0xFFFF);
                _ = PostMessageW(hwnd, WM_MOUSEWHEEL, wParam, screenLParam);
                return true;
            }

            case "drag_start":
                _ = PostMessageW(hwnd, WM_LBUTTONDOWN, (nint)MK_LBUTTON, lParam);
                return true;

            case "drag_move":
                _ = PostMessageW(hwnd, WM_MOUSEMOVE, (nint)MK_LBUTTON, lParam);
                return true;

            case "drag_end":
                _ = PostMessageW(hwnd, WM_LBUTTONUP, 0, lParam);
                return true;

            default:
                return false;
        }
    }

    private static ulong Compute64PointHash(ReadOnlySpan<byte> bgra, int w, int h, int stride)
    {
        ulong hash = 14695981039346656037UL;
        for (int gy = 0; gy < 8; gy++)
        {
            int sy = Math.Min(h - 1, (gy * h) / 8 + h / 16);
            int rowOff = sy * stride;
            for (int gx = 0; gx < 8; gx++)
            {
                int sx = Math.Min(w - 1, (gx * w) / 8 + w / 16);
                int p = rowOff + sx * 4;
                hash ^= bgra[p]; hash *= 1099511628211UL;
                hash ^= bgra[p + 1]; hash *= 1099511628211UL;
                hash ^= bgra[p + 2]; hash *= 1099511628211UL;
            }
        }
        return hash;
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(nint hWnd, uint Msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleBitmap(nint hdc, int cx, int cy);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFOHEADER pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint ho);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(nint hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool SetBrushOrgEx(nint hdc, int x, int y, nint lppt);

    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(nint hdcDest, int xDest, int yDest, int wDest, int hDest, nint hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);
}
