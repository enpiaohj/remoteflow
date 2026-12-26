using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>从 DXGI Desktop Duplication 提取的硬件光标形状与位置快照。</summary>
internal readonly record struct RemoteCursorShape(
    string PngBase64,
    int Width,
    int Height,
    int HotSpotX,
    int HotSpotY,
    ulong Hash);

internal readonly record struct RemoteCursorPosition(
    double NormX,
    double NormY,
    bool Visible);

/// <summary>
/// 零依赖 DXGI 硬件光标解码与 RGBA 32-bit PNG 编码器：
/// 完整支持 Windows 全部 3 种 DXGI 光标格式（Monochrome 1bpp / Color 32bpp BGRA / Masked Color 32bpp），
/// 供主控端在「游戏鼠标模式」下精确合成游戏内指针（对标网易 UU 远程 / Parsec / Moonlight）。
/// </summary>
[SupportedOSPlatform("windows")]
internal static class DxgiCursorEncoder
{
    internal const uint ShapeTypeMonochrome = 1;
    internal const uint ShapeTypeColor = 2;
    internal const uint ShapeTypeMaskedColor = 4;

    /// <summary>将 DXGI 原始光标缓冲区转换为透明背景 32-bit RGBA 像素数组。</summary>
    internal static bool TryConvertToRgba(
        uint shapeType,
        int width,
        int height,
        int pitch,
        ReadOnlySpan<byte> src,
        out byte[] rgba,
        out int outWidth,
        out int outHeight)
    {
        rgba = [];
        outWidth = 0;
        outHeight = 0;
        if (width <= 0 || height <= 0 || pitch <= 0 || width > 256 || height > 256)
            return false;

        if (shapeType == ShapeTypeMonochrome)
        {
            // Monochrome 光标上半部为 AND 掩码，下半部为 XOR 掩码，因此真实像素高度 = height / 2。
            int realH = height / 2;
            if (realH <= 0 || src.Length < pitch * height) return false;
            outWidth = width;
            outHeight = realH;
            rgba = new byte[width * realH * 4];
            for (int y = 0; y < realH; y++)
            {
                int andRow = y * pitch;
                int xorRow = (y + realH) * pitch;
                for (int x = 0; x < width; x++)
                {
                    int byteIdx = x >> 3;
                    int bitMask = 0x80 >> (x & 7);
                    bool andBit = (src[andRow + byteIdx] & bitMask) != 0;
                    bool xorBit = (src[xorRow + byteIdx] & bitMask) != 0;
                    int dst = (y * width + x) * 4;
                    if (!andBit && !xorBit)
                    {
                        // 黑色实心
                        rgba[dst] = 0; rgba[dst + 1] = 0; rgba[dst + 2] = 0; rgba[dst + 3] = 255;
                    }
                    else if (!andBit && xorBit)
                    {
                        // 白色实心
                        rgba[dst] = 255; rgba[dst + 1] = 255; rgba[dst + 2] = 255; rgba[dst + 3] = 255;
                    }
                    else if (andBit && xorBit)
                    {
                        // 反色提示（在暗/亮背景都可见的半透明白带黑边）
                        rgba[dst] = 255; rgba[dst + 1] = 255; rgba[dst + 2] = 255; rgba[dst + 3] = 220;
                    }
                    // andBit && !xorBit => 透明（默认 0,0,0,0）
                }
            }
            return true;
        }

        if (shapeType is ShapeTypeColor or ShapeTypeMaskedColor)
        {
            if (src.Length < pitch * height || pitch < width * 4) return false;
            outWidth = width;
            outHeight = height;
            rgba = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                int srcRow = y * pitch;
                int dstRow = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    int si = srcRow + x * 4;
                    int di = dstRow + x * 4;
                    byte b = src[si];
                    byte g = src[si + 1];
                    byte r = src[si + 2];
                    byte a = src[si + 3];
                    if (shapeType == ShapeTypeMaskedColor)
                    {
                        // Mask byte: 0x00 = 不透明直接替换；0xFF = XOR 反色（游戏准星/I 型光标）。
                        if (a == 0) a = 255;
                        else if (r == 0 && g == 0 && b == 0) a = 0; // 透明背景
                        else { r = (byte)(r ^ 0xFF); g = (byte)(g ^ 0xFF); b = (byte)(b ^ 0xFF); a = 220; }
                    }
                    rgba[di] = r;
                    rgba[di + 1] = g;
                    rgba[di + 2] = b;
                    rgba[di + 3] = a;
                }
            }
            return true;
        }

        return false;
    }

    /// <summary>编码 32-bit RGBA 像素为紧凑无损 PNG（零第三方依赖）。</summary>
    internal static byte[] EncodeRgbaPng(ReadOnlySpan<byte> rgba, int width, int height)
    {
        var scanlines = new byte[height * (1 + width * 4)];
        int rowBytes = width * 4;
        for (int y = 0; y < height; y++)
        {
            int dstRow = y * (1 + rowBytes);
            scanlines[dstRow] = 0; // filter None（光标极小，压缩率已极高）
            rgba.Slice(y * rowBytes, rowBytes).CopyTo(scanlines.AsSpan(dstRow + 1, rowBytes));
        }

        using var idatMs = new MemoryStream();
        using (var zlib = new ZLibStream(idatMs, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(scanlines);
        }
        var idat = idatMs.ToArray();

        using var png = new MemoryStream(64 + idat.Length);
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WriteChunk(png, "IHDR"u8, ihdr);
        WriteChunk(png, "IDAT"u8, idat);
        WriteChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    internal static ulong ComputeHash(uint shapeType, int width, int height, int hx, int hy, ReadOnlySpan<byte> raw)
    {
        ulong h = 14695981039346656037UL;
        void Mix(uint v) { h ^= v; h *= 1099511628211UL; }
        Mix(shapeType); Mix((uint)width); Mix((uint)height); Mix((uint)hx); Mix((uint)hy);
        for (int i = 0; i < raw.Length; i++)
        {
            h ^= raw[i];
            h *= 1099511628211UL;
        }
        return h;
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        output.Write(len);
        output.Write(type);
        output.Write(data);

        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc(crc, type);
        crc = UpdateCrc(crc, data);
        crc ^= 0xFFFFFFFFu;
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (int b = 0; b < 8; b++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return crc;
    }

    private const uint CursorShowing = 0x00000001;
    private const uint DiNormal = 0x0003;

    /// <summary>
    /// Win32 <c>GetCursorInfo + GetIconInfo + GetDIBits / DrawIconEx</c> 兜底光标形状提取器：
    /// 解决刚进入游戏鼠标模式时 DXGI 未发生形状变更（<c>PointerShapeBufferSize == 0</c>）或处于 GDI 回退时
    /// 客户端收不到初始游戏光标 PNG 导致游戏模式无指针的问题，完整支持 32-bit ARGB 游戏自定义光标与黑白反色光标。
    /// </summary>
    internal static bool TryCaptureOsCursor(
        out RemoteCursorShape shape,
        out IntPtr cursorHandle,
        out int screenX,
        out int screenY,
        out bool visible)
    {
        shape = default;
        cursorHandle = IntPtr.Zero;
        screenX = 0;
        screenY = 0;
        visible = false;

        var ci = new OS_CURSORINFO { Size = Marshal.SizeOf<OS_CURSORINFO>() };
        if (!GetCursorInfo(ref ci))
            return false;

        screenX = ci.ScreenPos.X;
        screenY = ci.ScreenPos.Y;
        visible = (ci.Flags & CursorShowing) != 0;
        cursorHandle = ci.Cursor;
        if (!visible || ci.Cursor == IntPtr.Zero)
            return false;

        if (!GetIconInfo(ci.Cursor, out var ii))
            return false;

        try
        {
            int w = 32;
            int h = 32;
            bool hasColor = ii.HbmColor != IntPtr.Zero;
            if (hasColor && GetObjectBitmap(ii.HbmColor, Marshal.SizeOf<OS_BITMAP>(), out var bmColor) != 0 && bmColor.Width > 0 && bmColor.Height > 0)
            {
                w = Math.Clamp(bmColor.Width, 1, 128);
                h = Math.Clamp(bmColor.Height, 1, 128);
            }
            else if (ii.HbmMask != IntPtr.Zero && GetObjectBitmap(ii.HbmMask, Marshal.SizeOf<OS_BITMAP>(), out var bmMask) != 0 && bmMask.Width > 0 && bmMask.Height > 0)
            {
                w = Math.Clamp(bmMask.Width, 1, 128);
                h = Math.Clamp(hasColor ? bmMask.Height : Math.Max(1, bmMask.Height / 2), 1, 128);
            }

            byte[]? rgba = null;
            if (hasColor)
            {
                rgba = TryExtractColorCursorRgba(ii.HbmColor, ii.HbmMask, w, h);
            }
            rgba ??= TryExtractViaDualBackgroundDraw(ci.Cursor, w, h);
            if (rgba is null)
                return false;

            var png = EncodeRgbaPng(rgba, w, h);
            if (png.Length is <= 32 or > 64 * 1024)
                return false;

            int hx = Math.Clamp((int)ii.XHotspot, 0, Math.Max(0, w - 1));
            int hy = Math.Clamp((int)ii.YHotspot, 0, Math.Max(0, h - 1));
            ulong hash = ComputeHash(ShapeTypeColor, w, h, hx, hy, rgba);
            shape = new RemoteCursorShape(Convert.ToBase64String(png), w, h, hx, hy, hash);
            return true;
        }
        finally
        {
            if (ii.HbmColor != IntPtr.Zero) DeleteObject(ii.HbmColor);
            if (ii.HbmMask != IntPtr.Zero) DeleteObject(ii.HbmMask);
        }
    }

    private static byte[]? TryExtractColorCursorRgba(IntPtr hbmColor, IntPtr hbmMask, int w, int h)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return null;
        try
        {
            var bmi = new OS_BITMAPINFOHEADER
            {
                Size = (uint)Marshal.SizeOf<OS_BITMAPINFOHEADER>(),
                Width = w,
                Height = -h,
                Planes = 1,
                BitCount = 32,
                Compression = 0,
            };
            var colorBgra = new byte[w * h * 4];
            if (GetDIBits(screenDc, hbmColor, 0, (uint)h, colorBgra, ref bmi, 0) == 0)
                return null;

            bool hasAlpha = false;
            for (int i = 3; i < colorBgra.Length; i += 4)
            {
                if (colorBgra[i] != 0) { hasAlpha = true; break; }
            }

            byte[]? maskBgra = null;
            if (!hasAlpha && hbmMask != IntPtr.Zero)
            {
                maskBgra = new byte[w * h * 4];
                if (GetDIBits(screenDc, hbmMask, 0, (uint)h, maskBgra, ref bmi, 0) == 0)
                    maskBgra = null;
            }

            var rgba = new byte[w * h * 4];
            bool anyVisible = false;
            for (int i = 0; i < colorBgra.Length; i += 4)
            {
                byte b = colorBgra[i];
                byte g = colorBgra[i + 1];
                byte r = colorBgra[i + 2];
                byte a = hasAlpha
                    ? colorBgra[i + 3]
                    : (maskBgra is not null && maskBgra[i] > 127 ? (byte)0 : (byte)255);
                if (a > 0) anyVisible = true;
                rgba[i] = r;
                rgba[i + 1] = g;
                rgba[i + 2] = b;
                rgba[i + 3] = a;
            }
            return anyVisible ? rgba : null;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static byte[]? TryExtractViaDualBackgroundDraw(IntPtr hCursor, int w, int h)
    {
        var onBlack = DrawCursorOnSolidBackground(hCursor, w, h, 0x00);
        var onWhite = DrawCursorOnSolidBackground(hCursor, w, h, 0xFF);
        if (onBlack is null || onWhite is null) return null;

        var rgba = new byte[w * h * 4];
        bool anyVisible = false;
        for (int i = 0; i < rgba.Length; i += 4)
        {
            byte bb = onBlack[i], bg = onBlack[i + 1], br = onBlack[i + 2];
            byte wb = onWhite[i], wg = onWhite[i + 1], wr = onWhite[i + 2];
            if (bb == 0 && bg == 0 && br == 0 && wb == 255 && wg == 255 && wr == 255)
            {
                // 透明背景
                continue;
            }
            if (bb == 255 && bg == 255 && br == 255 && wb == 0 && wg == 0 && wr == 0)
            {
                // XOR 反色（如文本 I 型光标）：渲染为高可见度白底反差像素
                rgba[i] = 255; rgba[i + 1] = 255; rgba[i + 2] = 255; rgba[i + 3] = 230;
                anyVisible = true;
                continue;
            }
            // 由黑白双底反推真实 Alpha 与预乘还原色
            int alpha = Math.Clamp(255 - ((wr - br) + (wg - bg) + (wb - bb)) / 3, 0, 255);
            if (alpha <= 0) continue;
            rgba[i] = (byte)Math.Clamp(br * 255 / alpha, 0, 255);
            rgba[i + 1] = (byte)Math.Clamp(bg * 255 / alpha, 0, 255);
            rgba[i + 2] = (byte)Math.Clamp(bb * 255 / alpha, 0, 255);
            rgba[i + 3] = (byte)alpha;
            anyVisible = true;
        }
        return anyVisible ? rgba : null;
    }

    private static byte[]? DrawCursorOnSolidBackground(IntPtr hCursor, int w, int h, byte fill)
    {
        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr dib = IntPtr.Zero;
        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return null;
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return null;

            var bmi = new OS_BITMAPINFOHEADER
            {
                Size = (uint)Marshal.SizeOf<OS_BITMAPINFOHEADER>(),
                Width = w,
                Height = -h,
                Planes = 1,
                BitCount = 32,
                Compression = 0,
            };
            dib = CreateDIBSection(memDc, ref bmi, 0, out var bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return null;

            var old = SelectObject(memDc, dib);
            try
            {
                var buf = new byte[w * h * 4];
                if (fill != 0) Array.Fill(buf, fill);
                Marshal.Copy(buf, 0, bits, buf.Length);
                if (!DrawIconEx(memDc, 0, 0, hCursor, w, h, 0, IntPtr.Zero, DiNormal))
                    return null;
                Marshal.Copy(bits, buf, 0, buf.Length);
                return buf;
            }
            finally
            {
                if (old != IntPtr.Zero) SelectObject(memDc, old);
            }
        }
        finally
        {
            if (dib != IntPtr.Zero) DeleteObject(dib);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OS_POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct OS_CURSORINFO
    {
        public int Size;
        public uint Flags;
        public IntPtr Cursor;
        public OS_POINT ScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OS_ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)] public bool FIcon;
        public uint XHotspot;
        public uint YHotspot;
        public IntPtr HbmMask;
        public IntPtr HbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OS_BITMAP
    {
        public int Type, Width, Height, WidthBytes;
        public ushort Planes, BitsPixel;
        public IntPtr Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OS_BITMAPINFOHEADER
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref OS_CURSORINFO pci);

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(IntPtr hIcon, out OS_ICONINFO piconinfo);

    [DllImport("user32.dll")]
    private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyWidth, uint istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
    private static extern int GetObjectBitmap(IntPtr h, int c, out OS_BITMAP pv);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint cLines, [Out] byte[] lpvBits, ref OS_BITMAPINFOHEADER lpbmi, uint usage);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref OS_BITMAPINFOHEADER pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);
}
