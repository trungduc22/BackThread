namespace BackThread.Host.Companion;

/// <summary>
/// Dependency-free, Native AOT-safe baseline YCbCr 4:2:0 JPEG encoder for BGRA32 buffers.
/// Works identically on Windows and Linux without GDI+, COM, or System.Drawing.
/// </summary>
public static class BaselineJpegEncoder
{
    private static readonly int[] ZigZag =
    [
         0,  1,  5,  6, 14, 15, 27, 28,
         2,  4,  7, 13, 16, 26, 29, 42,
         3,  8, 12, 17, 25, 30, 41, 43,
         9, 11, 18, 24, 31, 40, 44, 53,
        10, 19, 23, 32, 39, 45, 52, 54,
        20, 22, 33, 38, 46, 51, 55, 60,
        21, 34, 37, 47, 50, 56, 59, 61,
        35, 36, 48, 49, 57, 58, 62, 63
    ];

    private static readonly byte[] StdYQuant =
    [
        16, 11, 10, 16, 24, 40, 51, 61,
        12, 12, 14, 19, 26, 58, 60, 55,
        14, 13, 16, 24, 40, 57, 69, 56,
        14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77,
        24, 35, 55, 64, 81, 104, 113, 92,
        49, 64, 78, 87, 103, 121, 120, 101,
        72, 92, 95, 98, 112, 100, 103, 99
    ];

    private static readonly byte[] StdCQuant =
    [
        17, 18, 24, 47, 99, 99, 99, 99,
        18, 21, 26, 66, 99, 99, 99, 99,
        24, 26, 56, 99, 99, 99, 99, 99,
        47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99
    ];

    private static readonly byte[] YDcBits = [0, 0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0];
    private static readonly byte[] YDcVals = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
    private static readonly byte[] CDcBits = [0, 0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0];
    private static readonly byte[] CDcVals = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];

    private static readonly byte[] YAcBits = [0, 0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7D];
    private static readonly byte[] YAcVals =
    [
        0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07,
        0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xA1, 0x08, 0x23, 0x42, 0xB1, 0xC1, 0x15, 0x52, 0xD1, 0xF0,
        0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0A, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x25, 0x26, 0x27, 0x28,
        0x29, 0x2A, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49,
        0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69,
        0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
        0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7,
        0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3, 0xC4, 0xC5,
        0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xE1, 0xE2,
        0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF1, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8,
        0xF9, 0xFA
    ];

    private static readonly byte[] CAcBits = [0, 0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 0x77];
    private static readonly byte[] CAcVals =
    [
        0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71,
        0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91, 0xA1, 0xB1, 0xC1, 0x09, 0x23, 0x33, 0x52, 0xF0,
        0x15, 0x62, 0x72, 0xD1, 0x0A, 0x16, 0x24, 0x34, 0xE1, 0x25, 0xF1, 0x17, 0x18, 0x19, 0x1A, 0x26,
        0x27, 0x28, 0x29, 0x2A, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48,
        0x49, 0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68,
        0x69, 0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
        0x88, 0x89, 0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5,
        0xA6, 0xA7, 0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3,
        0xC4, 0xC5, 0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA,
        0xE2, 0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8,
        0xF9, 0xFA
    ];

    private static readonly (ushort Code, int Len)[] YDcLut = BuildLut(YDcBits, YDcVals);
    private static readonly (ushort Code, int Len)[] CDcLut = BuildLut(CDcBits, CDcVals);
    private static readonly (ushort Code, int Len)[] YAcLut = BuildLut(YAcBits, YAcVals);
    private static readonly (ushort Code, int Len)[] CAcLut = BuildLut(CAcBits, CAcVals);
    private static readonly float[] CosTable = BuildCosTable();

    public static byte[] EncodeBgra32(ReadOnlySpan<byte> bgra, int width, int height, int stride, int quality = 72)
    {
        if (width <= 0 || height <= 0 || stride < width * 4 || bgra.Length < stride * height)
            throw new ArgumentException("Invalid BGRA image dimensions.");

        int q = Math.Clamp(quality, 10, 98);
        int scale = q < 50 ? 5000 / q : 200 - q * 2;
        byte[] qY = ScaleQuantTable(StdYQuant, scale);
        byte[] qC = ScaleQuantTable(StdCQuant, scale);

        using var ms = new MemoryStream(Math.Max(4096, width * height / 3));
        // SOI + APP0
        ms.Write([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00]);
        WriteDqt(ms, 0, qY);
        WriteDqt(ms, 1, qC);
        // SOF0 (8-bit, 3 components: Y=2x2, Cb=1x1, Cr=1x1)
        ms.Write([0xFF, 0xC0, 0x00, 0x11, 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 3,
                  1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1]);
        WriteDht(ms, 0x00, YDcBits, YDcVals);
        WriteDht(ms, 0x10, YAcBits, YAcVals);
        WriteDht(ms, 0x01, CDcBits, CDcVals);
        WriteDht(ms, 0x11, CAcBits, CAcVals);
        // SOS
        ms.Write([0xFF, 0xDA, 0x00, 0x0C, 3, 1, 0x00, 2, 0x11, 3, 0x11, 0x00, 0x3F, 0x00]);

        var bw = new BitWriter(ms);
        Span<float> yBlock = stackalloc float[64];
        Span<float> cbBlock = stackalloc float[64];
        Span<float> crBlock = stackalloc float[64];
        Span<int> du = stackalloc int[64];
        int prevY = 0, prevCb = 0, prevCr = 0;

        for (int my = 0; my < height; my += 16)
        {
            for (int mx = 0; mx < width; mx += 16)
            {
                // 4 Y blocks (top-left, top-right, bottom-left, bottom-right)
                for (int by = 0; by < 2; by++)
                {
                    for (int bx = 0; bx < 2; bx++)
                    {
                        int ox = mx + bx * 8;
                        int oy = my + by * 8;
                        for (int y = 0; y < 8; y++)
                        {
                            int sy = Math.Min(oy + y, height - 1);
                            int rowOff = sy * stride;
                            for (int x = 0; x < 8; x++)
                            {
                                int sx = Math.Min(ox + x, width - 1);
                                int p = rowOff + sx * 4;
                                float b = bgra[p];
                                float g = bgra[p + 1];
                                float r = bgra[p + 2];
                                yBlock[y * 8 + x] = 0.299f * r + 0.587f * g + 0.114f * b - 128f;
                            }
                        }
                        ForwardDctQuant(yBlock, qY, du);
                        prevY = EncodeDu(ref bw, du, prevY, YDcLut, YAcLut);
                    }
                }

                // 1 subsampled Cb + 1 subsampled Cr across the 16x16 macroblock
                for (int cy = 0; cy < 8; cy++)
                {
                    int sy = Math.Min(my + cy * 2, height - 1);
                    int rowOff = sy * stride;
                    for (int cx = 0; cx < 8; cx++)
                    {
                        int sx = Math.Min(mx + cx * 2, width - 1);
                        int p = rowOff + sx * 4;
                        float b = bgra[p];
                        float g = bgra[p + 1];
                        float r = bgra[p + 2];
                        cbBlock[cy * 8 + cx] = -0.168736f * r - 0.331264f * g + 0.5f * b;
                        crBlock[cy * 8 + cx] = 0.5f * r - 0.418688f * g - 0.081312f * b;
                    }
                }

                ForwardDctQuant(cbBlock, qC, du);
                prevCb = EncodeDu(ref bw, du, prevCb, CDcLut, CAcLut);

                ForwardDctQuant(crBlock, qC, du);
                prevCr = EncodeDu(ref bw, du, prevCr, CDcLut, CAcLut);
            }
        }

        bw.FlushByteAlign();
        ms.Write([0xFF, 0xD9]); // EOI
        return ms.ToArray();
    }

    private static void ForwardDctQuant(ReadOnlySpan<float> src, byte[] quant, Span<int> dstZigZag)
    {
        Span<float> tmp = stackalloc float[64];
        for (int row = 0; row < 8; row++)
        {
            int r8 = row * 8;
            for (int u = 0; u < 8; u++)
            {
                float sum = 0f;
                for (int x = 0; x < 8; x++)
                    sum += src[r8 + x] * CosTable[x * 8 + u];
                float cu = u == 0 ? 0.70710678f : 1f;
                tmp[r8 + u] = 0.5f * cu * sum;
            }
        }

        for (int u = 0; u < 8; u++)
        {
            for (int v = 0; v < 8; v++)
            {
                float sum = 0f;
                for (int y = 0; y < 8; y++)
                    sum += tmp[y * 8 + u] * CosTable[y * 8 + v];
                float cv = v == 0 ? 0.70710678f : 1f;
                float coeff = 0.5f * cv * sum;
                int idx = v * 8 + u;
                dstZigZag[idx] = (int)MathF.Round(coeff / quant[idx]);
            }
        }
    }

    private static int EncodeDu(
        ref BitWriter bw,
        scoped ReadOnlySpan<int> naturalDct,
        int prevDc,
        (ushort Code, int Len)[] dcLut,
        (ushort Code, int Len)[] acLut)
    {
        int dc = naturalDct[0];
        int diff = dc - prevDc;
        if (diff == 0)
        {
            bw.WriteBits(dcLut[0].Code, dcLut[0].Len);
        }
        else
        {
            int abs = diff < 0 ? -diff : diff;
            int cat = BitSize(abs);
            bw.WriteBits(dcLut[cat].Code, dcLut[cat].Len);
            int val = diff < 0 ? diff - 1 : diff;
            bw.WriteBits((uint)val & ((1u << cat) - 1u), cat);
        }

        int lastNonZero = 0;
        for (int i = 63; i > 0; i--)
        {
            if (naturalDct[ZigZag[i]] != 0)
            {
                lastNonZero = i;
                break;
            }
        }

        int zeros = 0;
        for (int i = 1; i <= lastNonZero; i++)
        {
            int coeff = naturalDct[ZigZag[i]];
            if (coeff == 0)
            {
                zeros++;
                if (zeros == 16)
                {
                    bw.WriteBits(acLut[0xF0].Code, acLut[0xF0].Len);
                    zeros = 0;
                }
            }
            else
            {
                int abs = coeff < 0 ? -coeff : coeff;
                int cat = BitSize(abs);
                int sym = (zeros << 4) | cat;
                bw.WriteBits(acLut[sym].Code, acLut[sym].Len);
                int val = coeff < 0 ? coeff - 1 : coeff;
                bw.WriteBits((uint)val & ((1u << cat) - 1u), cat);
                zeros = 0;
            }
        }

        if (lastNonZero < 63)
            bw.WriteBits(acLut[0x00].Code, acLut[0x00].Len);

        return dc;
    }

    private static int BitSize(int v)
    {
        int b = 0;
        while (v > 0) { b++; v >>= 1; }
        return b;
    }

    private static byte[] ScaleQuantTable(byte[] std, int scale)
    {
        byte[] q = new byte[64];
        for (int i = 0; i < 64; i++)
        {
            int val = (std[ZigZag[i]] * scale + 50) / 100;
            q[ZigZag[i]] = (byte)Math.Clamp(val, 1, 255);
        }
        return q;
    }

    private static void WriteDqt(Stream ms, byte id, byte[] table)
    {
        ms.Write([0xFF, 0xDB, 0x00, 67, id]);
        Span<byte> ordered = stackalloc byte[64];
        for (int i = 0; i < 64; i++)
            ordered[i] = table[ZigZag[i]];
        ms.Write(ordered);
    }

    private static void WriteDht(Stream ms, byte info, byte[] bits, byte[] vals)
    {
        int len = 2 + 1 + 16 + vals.Length;
        ms.Write([0xFF, 0xC4, (byte)(len >> 8), (byte)len, info]);
        ms.Write(bits, 1, 16);
        ms.Write(vals, 0, vals.Length);
    }

    private static (ushort Code, int Len)[] BuildLut(byte[] bits, byte[] vals)
    {
        var lut = new (ushort Code, int Len)[256];
        int code = 0;
        int k = 0;
        for (int i = 1; i <= 16; i++)
        {
            for (int j = 0; j < bits[i]; j++)
            {
                lut[vals[k++]] = ((ushort)code, i);
                code++;
            }
            code <<= 1;
        }
        return lut;
    }

    private static float[] BuildCosTable()
    {
        float[] c = new float[64];
        for (int x = 0; x < 8; x++)
        {
            for (int u = 0; u < 8; u++)
                c[x * 8 + u] = MathF.Cos((2 * x + 1) * u * MathF.PI / 16f);
        }
        return c;
    }

    private ref struct BitWriter(MemoryStream dst)
    {
        private readonly MemoryStream stream = dst;
        private uint buffer = 0;
        private int count = 0;

        public void WriteBits(uint bits, int len)
        {
            buffer = (buffer << len) | (bits & ((1u << len) - 1u));
            count += len;
            while (count >= 8)
            {
                count -= 8;
                byte b = (byte)(buffer >> count);
                stream.WriteByte(b);
                if (b == 0xFF)
                    stream.WriteByte(0x00); // JPEG byte stuffing
            }
        }

        public void FlushByteAlign()
        {
            if (count > 0)
            {
                int pad = 8 - count;
                WriteBits((1u << pad) - 1u, pad);
            }
        }
    }
}
