using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace LUMOS.Companion;

/// <summary>
/// Bidirectional host clipboard helper supporting UTF-16 text and PNG / 32-bit DIB images on Windows.
/// </summary>
internal static class WinClipboardHelper
{
    private const UInt32 CfUnicodeText = 13;
    private const UInt32 CfDib = 8;
    private const UInt32 GmemMoveable = 0x0002;
    private static UInt32 _cfPng;

    private static UInt32 GetCfPng()
    {
        if (_cfPng == 0 && OperatingSystem.IsWindows())
        {
            _cfPng = RegisterClipboardFormatW("PNG");
        }

        return _cfPng;
    }

    public static Boolean TrySetText(String text)
    {
        if (!OperatingSystem.IsWindows() || String.IsNullOrEmpty(text)) return false;
        if (!OpenClipboardRetry()) return false;
        try
        {
            EmptyClipboard();
            Byte[] bytes = Encoding.Unicode.GetBytes(text + '\0');
            return SetClipboardBytes(CfUnicodeText, bytes);
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static String? TryGetText()
    {
        if (!OperatingSystem.IsWindows() || !IsClipboardFormatAvailable(CfUnicodeText)) return null;
        if (!OpenClipboardRetry()) return null;
        try
        {
            IntPtr hData = GetClipboardData(CfUnicodeText);
            if (hData == IntPtr.Zero) return null;
            IntPtr ptr = GlobalLock(hData);
            if (ptr == IntPtr.Zero) return null;
            try
            {
                return Marshal.PtrToStringUni(ptr);
            }
            finally
            {
                GlobalUnlock(hData);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static unsafe Boolean TrySetPngImage(Byte[] pngBytes)
    {
        if (!OperatingSystem.IsWindows() || pngBytes.Length < 8) return false;

        Byte[]? dibBytes = ConvertPngToDib32(pngBytes);
        if (!OpenClipboardRetry()) return false;
        try
        {
            EmptyClipboard();
            Boolean ok = false;
            UInt32 cfPng = GetCfPng();
            if (cfPng != 0)
            {
                ok |= SetClipboardBytes(cfPng, pngBytes);
            }

            if (dibBytes is { Length: > 40 })
            {
                ok |= SetClipboardBytes(CfDib, dibBytes);
            }

            return ok;
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static Byte[]? TryGetPngImage()
    {
        if (!OperatingSystem.IsWindows()) return null;
        UInt32 cfPng = GetCfPng();
        Boolean hasPng = cfPng != 0 && IsClipboardFormatAvailable(cfPng);
        Boolean hasDib = IsClipboardFormatAvailable(CfDib);
        if (!hasPng && !hasDib) return null;
        if (!OpenClipboardRetry()) return null;

        Byte[]? rawPng = null;
        Byte[]? rawDib = null;
        try
        {
            if (hasPng)
            {
                rawPng = GetClipboardBytes(cfPng);
            }

            if (rawPng is null && hasDib)
            {
                rawDib = GetClipboardBytes(CfDib);
            }
        }
        finally
        {
            CloseClipboard();
        }

        if (rawPng is { Length: > 8 }) return rawPng;
        if (rawDib is { Length: > 40 }) return ConvertDibToPng(rawDib);
        return null;
    }

    private static unsafe Byte[]? ConvertPngToDib32(Byte[] pngBytes)
    {
        try
        {
            using MemoryStream ms = new(pngBytes);
            using WriteableBitmap wb = WriteableBitmap.Decode(ms);
            Int32 w = wb.PixelSize.Width;
            Int32 h = wb.PixelSize.Height;
            if (w <= 0 || h <= 0 || w > 8192 || h > 8192) return null;

            Int32 pixelBytes = w * h * 4;
            Byte[] dib = new Byte[40 + pixelBytes];
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(0, 4), 40);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4, 4), w);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8, 4), h); // positive = bottom-up DIB
            BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(12, 2), 1);
            BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(14, 2), 32);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(16, 4), 0); // BI_RGB
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(20, 4), pixelBytes);

            using ILockedFramebuffer fb = wb.Lock();
            Byte* srcBase = (Byte*)fb.Address.ToPointer();
            Int32 rowBytes = w * 4;
            Boolean swapRb = fb.Format == PixelFormat.Rgba8888;
            for (Int32 y = 0; y < h; y++)
            {
                Byte* srcRow = srcBase + (y * fb.RowBytes);
                Int32 dstOff = 40 + ((h - 1 - y) * rowBytes);
                if (!swapRb)
                {
                    Marshal.Copy((IntPtr)srcRow, dib, dstOff, rowBytes);
                }
                else
                {
                    for (Int32 x = 0; x < w; x++)
                    {
                        Int32 s = x * 4;
                        Int32 d = dstOff + s;
                        dib[d] = srcRow[s + 2];
                        dib[d + 1] = srcRow[s + 1];
                        dib[d + 2] = srcRow[s];
                        dib[d + 3] = srcRow[s + 3];
                    }
                }
            }

            return dib;
        }
        catch
        {
            return null;
        }
    }

    private static unsafe Byte[]? ConvertDibToPng(Byte[] dib)
    {
        try
        {
            if (dib.Length < 40) return null;
            Int32 hdrSize = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(0, 4));
            Int32 w = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(4, 4));
            Int32 rawH = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(8, 4));
            Int16 bpp = BinaryPrimitives.ReadInt16LittleEndian(dib.AsSpan(14, 2));
            Int32 compression = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(16, 4));
            Int32 h = Math.Abs(rawH);
            if (hdrSize < 40 || w <= 0 || h <= 0 || w > 4096 || h > 4096 || (bpp != 24 && bpp != 32)) return null;

            Int32 dataOff = hdrSize;
            if (compression == 3 && hdrSize == 40) dataOff += 12; // BI_BITFIELDS masks
            Int32 srcStride = (((w * bpp) + 31) / 32) * 4;
            if (dataOff + (srcStride * h) > dib.Length) return null;

            Byte[] rawScanlines = new Byte[h * (1 + (w * 3))];
            for (Int32 y = 0; y < h; y++)
            {
                Int32 srcY = rawH > 0 ? (h - 1 - y) : y;
                Int32 srcRowOff = dataOff + (srcY * srcStride);
                Int32 dstRowOff = y * (1 + (w * 3));
                rawScanlines[dstRowOff] = 0; // PNG filter = None
                Int32 step = bpp == 32 ? 4 : 3;
                for (Int32 x = 0; x < w; x++)
                {
                    Int32 s = srcRowOff + (x * step);
                    Int32 d = dstRowOff + 1 + (x * 3);
                    rawScanlines[d] = dib[s + 2];     // R
                    rawScanlines[d + 1] = dib[s + 1]; // G
                    rawScanlines[d + 2] = dib[s];     // B
                }
            }

            return EncodeRgb24Png(w, h, rawScanlines);
        }
        catch
        {
            return null;
        }
    }

    private static Byte[] EncodeRgb24Png(Int32 width, Int32 height, Byte[] rawScanlines)
    {
        using MemoryStream idatMs = new();
        using (ZLibStream zs = new(idatMs, CompressionLevel.Fastest, leaveOpen: true))
        {
            zs.Write(rawScanlines, 0, rawScanlines.Length);
        }

        Byte[] idat = idatMs.ToArray();
        Byte[] ihdr = new Byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // 8-bit depth
        ihdr[9] = 2; // RGB24

        using MemoryStream png = new(64 + idat.Length);
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WritePngChunk(png, "IHDR"u8, ihdr);
        WritePngChunk(png, "IDAT"u8, idat);
        WritePngChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void WritePngChunk(MemoryStream ms, ReadOnlySpan<Byte> type, ReadOnlySpan<Byte> data)
    {
        Span<Byte> lenBuf = stackalloc Byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        ms.Write(lenBuf);
        ms.Write(type);
        ms.Write(data);

        UInt32 crc = 0xFFFFFFFFU;
        for (Int32 i = 0; i < type.Length; i++) crc = UpdateCrc32(crc, type[i]);
        for (Int32 i = 0; i < data.Length; i++) crc = UpdateCrc32(crc, data[i]);
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, ~crc);
        ms.Write(lenBuf);
    }

    private static UInt32 UpdateCrc32(UInt32 crc, Byte b)
    {
        crc ^= b;
        for (Int32 k = 0; k < 8; k++)
        {
            crc = (crc & 1U) != 0 ? (0xEDB88320U ^ (crc >> 1)) : (crc >> 1);
        }

        return crc;
    }

    private static Boolean OpenClipboardRetry()
    {
        for (Int32 i = 0; i < 6; i++)
        {
            if (OpenClipboard(IntPtr.Zero)) return true;
            Thread.Sleep(10);
        }

        return false;
    }

    private static Boolean SetClipboardBytes(UInt32 format, Byte[] data)
    {
        IntPtr hMem = GlobalAlloc(GmemMoveable, (UIntPtr)data.Length);
        if (hMem == IntPtr.Zero) return false;
        IntPtr ptr = GlobalLock(hMem);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(hMem);
            return false;
        }

        Marshal.Copy(data, 0, ptr, data.Length);
        GlobalUnlock(hMem);
        if (SetClipboardData(format, hMem) == IntPtr.Zero)
        {
            GlobalFree(hMem);
            return false;
        }

        return true;
    }

    private static Byte[]? GetClipboardBytes(UInt32 format)
    {
        IntPtr hData = GetClipboardData(format);
        if (hData == IntPtr.Zero) return null;
        UIntPtr size = GlobalSize(hData);
        if (size == UIntPtr.Zero || (UInt64)size > 16UL * 1024UL * 1024UL) return null;
        IntPtr ptr = GlobalLock(hData);
        if (ptr == IntPtr.Zero) return null;
        try
        {
            Byte[] buf = new Byte[(Int32)size];
            Marshal.Copy(ptr, buf, 0, buf.Length);
            return buf;
        }
        finally
        {
            GlobalUnlock(hData);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern Boolean OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern Boolean CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern Boolean EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern Boolean IsClipboardFormatAvailable(UInt32 format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(UInt32 uFormat);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(UInt32 uFormat, IntPtr hMem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern UInt32 RegisterClipboardFormatW(String lpszFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(UInt32 uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern Boolean GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr hMem);
}
