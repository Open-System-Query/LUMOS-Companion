using System.Buffers.Binary;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace LUMOS.Companion;

/// <summary>
/// Hardware-accelerated Avalonia + SkiaSharp GPU vector rendering surface for LUMOS LD02 display lists.
/// Renders LUMOS Aura, Mosaic, LUMUI apps, cached image textures, synced FreeType/OTF font faces,
/// and live hardware-decoded video viewports natively at full Windows HiDPI resolution at 60-120 FPS.
/// </summary>
internal sealed class LumuiVectorSurface : Control
{
    private enum DrawOp : Byte
    {
        SetClip = 0x01,
        ResetClip = 0x02,
        FillRect = 0x03,
        FillVGrad = 0x04,
        StrokeRect = 0x05,
        DrawThickLine = 0x06,
        FillRoundedRect = 0x07,
        FillGlossyRoundedRect = 0x08,
        StrokeRoundedRect = 0x09,
        FillCircle = 0x0A,
        CircleOutline = 0x0B,
        DrawArc = 0x0C,
        DrawText = 0x0D,
        DrawGlyphCentered = 0x0E,
        DrawImage = 0x0F,
        AuraPrismWallpaper = 0x10,
        AuraWaveDock = 0x11,
        VideoViewport = 0x12
    }

    private readonly Object _sync = new();
    private readonly SKTypeface?[] _typefaces = new SKTypeface?[8];
    private readonly Dictionary<(Int32 Style, Int32 Px, Int32 Codepoint), (SKPath Path, SKRect TightBounds)> _glyphPathCache = [];
    private readonly Dictionary<UInt64, SKImage> _imageCache = [];
    private readonly LinkedList<UInt64> _imageLru = [];
    private readonly Dictionary<(Int32 W, Int32 H, Byte Dim, Boolean IsDark), SKImage> _auraWallCache = [];

    private CompanionVideoEngine? _videoEngine;
    private Byte[]? _displayList;
    private Int32 _logicalW;
    private Int32 _logicalH;
    private Boolean _disposed;

    public Int32 LogicalWidth => _logicalW;
    public Int32 LogicalHeight => _logicalH;

    private static String FontCacheDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LUMOS-Companion",
        "font-cache");

    public LumuiVectorSurface()
    {
        ClipToBounds = true;
        LoadCachedFontsFromDisk();
    }

    public void AttachVideoEngine(CompanionVideoEngine videoEngine)
    {
        _videoEngine = videoEngine;
    }

    /// <summary>
    /// Returns a bitmask of LUMOS font styles (0..7) not yet cached on disk so the client can
    /// request them once from the connected LUMOS device.
    /// </summary>
    public Byte GetMissingFontStyleMask()
    {
        Byte mask = 0;
        lock (_sync)
        {
            for (Int32 i = 0; i < 8; i++)
            {
                if (_typefaces[i] is null)
                {
                    mask |= (Byte)(1 << i);
                }
            }
        }

        return mask;
    }

    public void InstallFontAsset(Byte style, Byte[] fontBytes)
    {
        if (style >= 8 || fontBytes.Length < 64) return;
        try
        {
            Directory.CreateDirectory(FontCacheDir);
            String path = Path.Combine(FontCacheDir, $"style_{style}.font");
            File.WriteAllBytes(path, fontBytes);
        }
        catch { }

        SKTypeface? tf = SKTypeface.FromData(SKData.CreateCopy(fontBytes));
        if (tf is null) return;

        SKTypeface? old;
        List<SKPath> oldGlyphPaths = [];
        lock (_sync)
        {
            old = _typefaces[style];
            _typefaces[style] = tf;
            foreach ((SKPath gp, _) in _glyphPathCache.Values) oldGlyphPaths.Add(gp);
            _glyphPathCache.Clear();
        }

        old?.Dispose();
        foreach (SKPath gp in oldGlyphPaths) gp.Dispose();
    }

    public unsafe void InstallImageAsset(UInt64 imageId, Int32 w, Int32 h, Byte codec, Byte flags, Byte[] payload)
    {
        if (_disposed || w <= 0 || h <= 0 || payload.Length == 0) return;

        SKImage? img = null;
        try
        {
            if (codec is DesktopProtocolClient.ImageCodecJpeg or DesktopProtocolClient.ImageCodecPng)
            {
                img = SKImage.FromEncodedData(payload);
            }
            else if (codec == DesktopProtocolClient.ImageCodecRawBgra32)
            {
                Int32 need = w * h * 4;
                if (payload.Length >= need)
                {
                    SKAlphaType alphaType = (flags & DesktopProtocolClient.ImageFlagStraightAlpha) != 0 ? SKAlphaType.Unpremul : SKAlphaType.Opaque;
                    SKImageInfo info = new(w, h, SKColorType.Bgra8888, alphaType);
                    fixed (Byte* ptr = payload)
                    {
                        img = SKImage.FromPixelCopy(info, (IntPtr)ptr, w * 4);
                    }
                }
            }
            else if (codec == DesktopProtocolClient.ImageCodecRle32)
            {
                UInt32[] argb = new UInt32[w * h];
                if (DecodeRle32Image(payload, w, h, argb))
                {
                    SKAlphaType alphaType = (flags & DesktopProtocolClient.ImageFlagStraightAlpha) != 0 ? SKAlphaType.Unpremul : SKAlphaType.Opaque;
                    SKImageInfo info = new(w, h, SKColorType.Bgra8888, alphaType);
                    fixed (UInt32* ptr = argb)
                    {
                        img = SKImage.FromPixelCopy(info, (IntPtr)ptr, w * 4);
                    }
                }
            }
        }
        catch
        {
            img?.Dispose();
            return;
        }

        if (img is null) return;

        Boolean isVolatile = (flags & DesktopProtocolClient.ImageFlagVolatile) != 0;
        List<SKImage> toDispose = [];

        lock (_sync)
        {
            if (_imageCache.TryGetValue(imageId, out SKImage? prev))
            {
                toDispose.Add(prev);
            }

            _imageCache[imageId] = img;
            if (!isVolatile)
            {
                _imageLru.Remove(imageId);
                _imageLru.AddLast(imageId);
                while (_imageLru.Count > 160)
                {
                    UInt64 oldest = _imageLru.First!.Value;
                    _imageLru.RemoveFirst();
                    if (_imageCache.Remove(oldest, out SKImage? evicted))
                    {
                        toDispose.Add(evicted);
                    }
                }
            }
        }

        foreach (SKImage d in toDispose) d.Dispose();
    }

    public void UpdateDisplayList(Int32 logicalW, Int32 logicalH, Byte[] opcodes)
    {
        lock (_sync)
        {
            _logicalW = logicalW;
            _logicalH = logicalH;
            _displayList = opcodes;
        }

        InvalidateVisual();
    }

    public void ClearSessionState()
    {
        List<SKImage> toDispose = [];
        lock (_sync)
        {
            _displayList = null;
            _logicalW = 0;
            _logicalH = 0;
            toDispose.AddRange(_imageCache.Values);
            _imageCache.Clear();
            _imageLru.Clear();
        }

        foreach (SKImage img in toDispose) img.Dispose();
        _videoEngine?.StopActivePlayback();
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        Byte[]? ops;
        Int32 lw;
        Int32 lh;
        lock (_sync)
        {
            ops = _displayList;
            lw = _logicalW;
            lh = _logicalH;
        }

        if (ops is null || ops.Length == 0 || lw <= 0 || lh <= 0 || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }

        context.Custom(new DisplayListDrawOp(this, new Rect(0, 0, Bounds.Width, Bounds.Height), lw, lh, ops));
    }

    private sealed class DisplayListDrawOp(LumuiVectorSurface owner, Rect bounds, Int32 lw, Int32 lh, Byte[] ops) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public Boolean Equals(ICustomDrawOperation? other) => false;
        public Boolean HitTest(Point p) => bounds.Contains(p);
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            ISkiaSharpApiLeaseFeature? leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null) return;
            using ISkiaSharpApiLease lease = leaseFeature.Lease();
            owner.ExecuteDisplayList(lease.SkCanvas, (Single)bounds.Width, (Single)bounds.Height, lw, lh, ops);
        }
    }

    private void ExecuteDisplayList(SKCanvas canvas, Single dstW, Single dstH, Int32 logicalW, Int32 logicalH, Byte[] ops)
    {
        canvas.Save();
        canvas.Scale(dstW / logicalW, dstH / logicalH);

        using SKPaint fillPaint = new() { IsAntialias = true, Style = SKPaintStyle.Fill };
        using SKPaint strokePaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
        using SKPaint imgPaint = new() { IsAntialias = true };
        using SKFont font = new() { Subpixel = true, Edging = SKFontEdging.Antialias };

        Int32 pos = 0;
        Int32 len = ops.Length;
        Boolean clipActive = false;
        Boolean sawVideoViewport = false;
        ReadOnlySpan<Byte> span = ops;

        while (pos < len)
        {
            DrawOp op = (DrawOp)span[pos++];
            switch (op)
            {
                case DrawOp.SetClip:
                {
                    if (pos + 8 > len) { pos = len; break; }
                    Int16 x0 = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos, 2));
                    Int16 y0 = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 2, 2));
                    Int16 x1 = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 4, 2));
                    Int16 y1 = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 6, 2));
                    pos += 8;
                    if (clipActive) canvas.Restore();
                    canvas.Save();
                    canvas.ClipRect(new SKRect(x0, y0, x1, y1));
                    clipActive = true;
                    break;
                }

                case DrawOp.ResetClip:
                {
                    if (clipActive)
                    {
                        canvas.Restore();
                        clipActive = false;
                    }

                    break;
                }

                case DrawOp.FillRect:
                {
                    if (pos + 12 > len) { pos = len; break; }
                    Int16 x = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos, 2));
                    Int16 y = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 2, 2));
                    Int16 w = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 4, 2));
                    Int16 h = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 6, 2));
                    UInt32 argb = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 8, 4));
                    pos += 12;
                    fillPaint.Shader = null;
                    fillPaint.Color = new SKColor(argb);
                    fillPaint.IsAntialias = false;
                    canvas.DrawRect(x, y, w, h, fillPaint);
                    fillPaint.IsAntialias = true;
                    break;
                }

                case DrawOp.FillVGrad:
                {
                    if (pos + 16 > len) { pos = len; break; }
                    Int16 x = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos, 2));
                    Int16 y = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 2, 2));
                    Int16 w = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 4, 2));
                    Int16 h = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 6, 2));
                    UInt32 topCol = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 8, 4));
                    UInt32 botCol = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 12, 4));
                    pos += 16;
                    using SKShader sh = SKShader.CreateLinearGradient(
                        new SKPoint(x, y), new SKPoint(x, y + h),
                        [new SKColor(topCol), new SKColor(botCol)], SKShaderTileMode.Clamp);
                    fillPaint.Color = SKColors.White;
                    fillPaint.Shader = sh;
                    canvas.DrawRect(x, y, w, h, fillPaint);
                    fillPaint.Shader = null;
                    break;
                }

                case DrawOp.StrokeRect:
                {
                    if (pos + 14 > len) { pos = len; break; }
                    Int16 x = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos, 2));
                    Int16 y = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 2, 2));
                    Int16 w = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 4, 2));
                    Int16 h = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 6, 2));
                    Int16 thick = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 8, 2));
                    UInt32 argb = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 10, 4));
                    pos += 14;
                    Single t = Math.Max(1f, thick);
                    Single half = t * 0.5f;
                    strokePaint.Color = new SKColor(argb);
                    strokePaint.StrokeWidth = t;
                    canvas.DrawRect(x + half, y + half, Math.Max(0f, w - t), Math.Max(0f, h - t), strokePaint);
                    break;
                }

                case DrawOp.DrawThickLine:
                {
                    if (pos + 24 > len) { pos = len; break; }
                    Single x0 = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(pos, 4));
                    Single y0 = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(pos + 4, 4));
                    Single x1 = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(pos + 8, 4));
                    Single y1 = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(pos + 12, 4));
                    Single thick = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(pos + 16, 4));
                    UInt32 argb = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 20, 4));
                    pos += 24;
                    strokePaint.Color = new SKColor(argb);
                    strokePaint.StrokeWidth = MathF.Max(1.0f, thick);
                    canvas.DrawLine(x0, y0, x1, y1, strokePaint);
                    break;
                }

                case DrawOp.FillRoundedRect:
                {
                    if (pos + 14 > len) { pos = len; break; }
                    Int16 x = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos, 2));
                    Int16 y = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 2, 2));
                    Int16 w = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 4, 2));
                    Int16 h = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 6, 2));
                    Int16 rad = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 8, 2));
                    UInt32 argb = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 10, 4));
                    pos += 14;
                    fillPaint.Shader = null;
                    fillPaint.Color = new SKColor(argb);
                    canvas.DrawRoundRect(x, y, w, h, rad, rad, fillPaint);
                    break;
                }

                case DrawOp.FillGlossyRoundedRect:
                {
                    if (pos + 19 > len) { pos = len; break; }
                    Int16 x = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos, 2));
                    Int16 y = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 2, 2));
                    Int16 w = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 4, 2));
                    Int16 h = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 6, 2));
                    Int16 rad = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 8, 2));
                    UInt32 topCol = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 10, 4));
                    UInt32 botCol = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 14, 4));
                    Boolean sheen = span[pos + 18] != 0;
                    pos += 19;

                    using SKShader grad = SKShader.CreateLinearGradient(
                        new SKPoint(x, y), new SKPoint(x, y + h),
                        [new SKColor(topCol), new SKColor(botCol)], SKShaderTileMode.Clamp);
                    fillPaint.Color = SKColors.White;
                    fillPaint.Shader = grad;
                    canvas.DrawRoundRect(x, y, w, h, rad, rad, fillPaint);
                    fillPaint.Shader = null;

                    if (sheen && h > 4)
                    {
                        Single halfH = h * 0.46f;
                        canvas.Save();
                        using SKRoundRect rrect = new(new SKRect(x, y, x + w, y + h), rad, rad);
                        canvas.ClipRoundRect(rrect, antialias: true);
                        using SKShader sheenSh = SKShader.CreateLinearGradient(
                            new SKPoint(x, y), new SKPoint(x, y + halfH),
                            [new SKColor(255, 255, 255, 48), new SKColor(255, 255, 255, 14)], SKShaderTileMode.Clamp);
                        fillPaint.Color = SKColors.White;
                        fillPaint.Shader = sheenSh;
                        canvas.DrawRect(x, y, w, halfH, fillPaint);
                        fillPaint.Shader = null;
                        canvas.Restore();
                    }

                    break;
                }

                case DrawOp.StrokeRoundedRect:
                {
                    if (pos + 16 > len) { pos = len; break; }
                    Int16 x = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos, 2));
                    Int16 y = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 2, 2));
                    Int16 w = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 4, 2));
                    Int16 h = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 6, 2));
                    Int16 rad = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 8, 2));
                    Int16 thick = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 10, 2));
                    UInt32 argb = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 12, 4));
                    pos += 16;
                    Single t = Math.Max(1f, thick);
                    Single half = t * 0.5f;
                    strokePaint.Color = new SKColor(argb);
                    strokePaint.StrokeWidth = t;
                    canvas.DrawRoundRect(x + half, y + half, Math.Max(0f, w - t), Math.Max(0f, h - t), rad, rad, strokePaint);
                    break;
                }

                case DrawOp.FillCircle:
                {
                    if (pos + 10 > len) { pos = len; break; }
                    Int16 cx = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos, 2));
                    Int16 cy = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 2, 2));
                    Int16 rad = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 4, 2));
                    UInt32 argb = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 6, 4));
                    pos += 10;
                    fillPaint.Shader = null;
                    fillPaint.Color = new SKColor(argb);
                    canvas.DrawCircle(cx, cy, rad, fillPaint);
                    break;
                }

                case DrawOp.CircleOutline:
                {
                    if (pos + 14 > len) { pos = len; break; }
                    Int16 cx = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos, 2));
                    Int16 cy = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 2, 2));
                    Int16 rad = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 4, 2));
                    Single thick = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(pos + 6, 4));
                    UInt32 argb = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 10, 4));
                    pos += 14;
                    Single t = MathF.Max(1.0f, thick);
                    strokePaint.Color = new SKColor(argb);
                    strokePaint.StrokeWidth = t;
                    canvas.DrawCircle(cx, cy, MathF.Max(0.5f, rad - (t * 0.5f)), strokePaint);
                    break;
                }

                case DrawOp.DrawArc:
                {
                    if (pos + 22 > len) { pos = len; break; }
                    Int16 cx = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos, 2));
                    Int16 cy = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 2, 2));
                    Int16 rad = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 4, 2));
                    Single thick = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(pos + 6, 4));
                    Single startDeg = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(pos + 10, 4));
                    Single endDeg = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(pos + 14, 4));
                    UInt32 argb = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 18, 4));
                    pos += 22;
                    Single sweep = endDeg - startDeg;
                    if (sweep <= 0f) sweep += 360f;
                    if (sweep > 360f) sweep = 360f;
                    strokePaint.Color = new SKColor(argb);
                    strokePaint.StrokeWidth = MathF.Max(1.0f, thick);
                    using SKPath path = new();
                    path.AddArc(new SKRect(cx - rad, cy - rad, cx + rad, cy + rad), startDeg, sweep);
                    canvas.DrawPath(path, strokePaint);
                    break;
                }

                case DrawOp.DrawText:
                {
                    if (pos + 15 > len) { pos = len; break; }
                    Int16 x = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos, 2));
                    Int16 baselineY = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 2, 2));
                    Int16 px = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 4, 2));
                    Int16 maxW = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 6, 2));
                    Byte style = span[pos + 8];
                    UInt32 argb = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 9, 4));
                    UInt16 utf8Len = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(pos + 13, 2));
                    pos += 15;
                    if (pos + utf8Len > len) { pos = len; break; }
                    String text = Encoding.UTF8.GetString(span.Slice(pos, utf8Len));
                    pos += utf8Len;

                    SKTypeface tf = ResolveTypeface(style, text.Length > 0 ? Char.ConvertToUtf32(text, 0) : 0);
                    font.Typeface = tf;
                    font.Size = Math.Max(6, (Int32)px);
                    fillPaint.Shader = null;
                    fillPaint.Color = new SKColor(argb);

                    if (maxW > 0)
                    {
                        canvas.Save();
                        canvas.ClipRect(new SKRect(x - 2, baselineY - (px * 1.4f), x + maxW + 1, baselineY + (px * 0.6f)));
                        canvas.DrawText(text, x, baselineY, SKTextAlign.Left, font, fillPaint);
                        canvas.Restore();
                    }
                    else
                    {
                        canvas.DrawText(text, x, baselineY, SKTextAlign.Left, font, fillPaint);
                    }

                    break;
                }

                case DrawOp.DrawGlyphCentered:
                {
                    if (pos + 15 > len) { pos = len; break; }
                    Int16 cx = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos, 2));
                    Int16 cy = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 2, 2));
                    Int32 codepoint = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(pos + 4, 4));
                    Int16 px = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 8, 2));
                    Byte style = span[pos + 10];
                    UInt32 argb = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 11, 4));
                    pos += 15;

                    Int32 clampedPx = Math.Max(6, (Int32)px);
                    SKTypeface tf = ResolveTypeface(style, codepoint);
                    font.Typeface = tf;
                    font.Size = clampedPx;
                    fillPaint.Shader = null;
                    fillPaint.Color = new SKColor(argb);

                    // Use exact vector outline TightBounds so Font Awesome / icon glyphs center
                    // to sub-pixel precision inside every button, badge, and dock tile regardless
                    // of DirectWrite / OTF CFF font advance bearings.
                    (SKPath? gpath, SKRect tb) = GetOrBuildCenteredGlyphPath(tf, style, clampedPx, codepoint, font);
                    if (gpath is not null && tb.Width > 0.01f && tb.Height > 0.01f)
                    {
                        canvas.Save();
                        canvas.Translate(cx - tb.MidX, cy - tb.MidY);
                        canvas.DrawPath(gpath, fillPaint);
                        canvas.Restore();
                    }
                    else
                    {
                        String glyphStr = Char.ConvertFromUtf32(codepoint);
                        font.MeasureText(glyphStr, out SKRect gb);
                        Single drawX = cx - (gb.Left + (gb.Width * 0.5f));
                        Single drawY = cy - (gb.Top + (gb.Height * 0.5f));
                        canvas.DrawText(glyphStr, drawX, drawY, SKTextAlign.Left, font, fillPaint);
                    }

                    break;
                }

                case DrawOp.DrawImage:
                {
                    if (pos + 25 > len) { pos = len; break; }
                    UInt64 imageId = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(pos, 8));
                    Int16 imgDstX = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 8, 2));
                    Int16 imgDstY = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 10, 2));
                    Int16 imgDstW = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 12, 2));
                    Int16 imgDstH = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 14, 2));
                    Int16 srcW = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 16, 2));
                    Int16 srcH = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 18, 2));
                    Byte mode = span[pos + 20];
                    UInt32 tintOrBg = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 21, 4));
                    pos += 25;

                    DrawCachedImage(canvas, imageId, imgDstX, imgDstY, imgDstW, imgDstH, srcW, srcH, mode, tintOrBg, fillPaint, imgPaint);
                    break;
                }

                case DrawOp.AuraPrismWallpaper:
                {
                    if (pos + 10 > len) { pos = len; break; }
                    Int16 x = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos, 2));
                    Int16 y = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 2, 2));
                    Int16 w = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 4, 2));
                    Int16 h = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 6, 2));
                    Byte dimAlpha = span[pos + 8];
                    Boolean isDark = span[pos + 9] != 0;
                    pos += 10;

                    SKImage? wall = GetOrBuildAuraPrismWallpaper(w, h, dimAlpha, isDark);
                    if (wall is not null)
                    {
                        canvas.DrawImage(wall, new SKRect(x, y, x + w, y + h), new SKSamplingOptions(SKFilterMode.Linear), imgPaint);
                    }

                    break;
                }

                case DrawOp.AuraWaveDock:
                {
                    if (pos + 15 > len) { pos = len; break; }
                    Int16 x = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos, 2));
                    Int16 y = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 2, 2));
                    Int16 w = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 4, 2));
                    Int16 h = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 6, 2));
                    Int16 topOff = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 8, 2));
                    Int16 rimH = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 10, 2));
                    Int16 valleyMilli = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 12, 2));
                    Boolean isDark = span[pos + 14] != 0;
                    pos += 15;

                    DrawAuraWaveDockVector(canvas, x, y, w, h, topOff, rimH, valleyMilli, isDark, fillPaint, strokePaint);
                    break;
                }

                case DrawOp.VideoViewport:
                {
                    if (pos + 32 > len) { pos = len; break; }
                    UInt32 mediaId = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos, 4));
                    Int16 x = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 4, 2));
                    Int16 y = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 6, 2));
                    Int16 w = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 8, 2));
                    Int16 h = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(pos + 10, 2));
                    Int64 posMs = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(pos + 12, 8));
                    Int64 durMs = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(pos + 20, 8));
                    UInt16 speedX100 = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(pos + 28, 2));
                    Byte vflags = span[pos + 30];
                    Byte extLen = span[pos + 31];
                    pos += 32;
                    if (pos + extLen > len) { pos = len; break; }
                    String ext = extLen > 0 ? Encoding.ASCII.GetString(span.Slice(pos, extLen)) : ".mp4";
                    pos += extLen;

                    Boolean playing = (vflags & 1) != 0;
                    Int32 aspectMode = (vflags >> 1) & 3;
                    sawVideoViewport = true;
                    _ = durMs;

                    _videoEngine?.SyncViewport(mediaId, ext, posMs / 1000.0, playing, speedX100 / 100.0f);
                    DrawVideoViewport(canvas, mediaId, x, y, w, h, aspectMode, playing, fillPaint, imgPaint);
                    break;
                }

                default:
                    pos = len;
                    break;
            }
        }

        if (!sawVideoViewport)
        {
            // Keep decode thread idle when user navigates out of Video player
            _videoEngine?.StopActivePlayback();
        }

        if (clipActive) canvas.Restore();
        canvas.Restore();
    }

    private void DrawCachedImage(
        SKCanvas canvas,
        UInt64 imageId,
        Int32 dstX,
        Int32 dstY,
        Int32 dstW,
        Int32 dstH,
        Int32 srcW,
        Int32 srcH,
        Byte mode,
        UInt32 tintOrBg,
        SKPaint fillPaint,
        SKPaint imgPaint)
    {
        SKImage? img;
        lock (_sync)
        {
            _imageCache.TryGetValue(imageId, out img);
        }

        if (img is null) return;
        SKSamplingOptions sampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

        switch (mode)
        {
            case 0: // Opaque
            case 1: // StraightAlpha
                canvas.DrawImage(img, new SKRect(dstX, dstY, dstX + dstW, dstY + dstH), sampling, imgPaint);
                break;

            case 2: // OpaqueClipped
                canvas.DrawImage(img, new SKRect(0, 0, Math.Min(img.Width, dstW), Math.Min(img.Height, dstH)), new SKRect(dstX, dstY, dstX + dstW, dstY + dstH), sampling, imgPaint);
                break;

            case 3: // ScaledFill (center-crop cover)
            {
                Single scale = MathF.Min((Single)img.Width / Math.Max(1, dstW), (Single)img.Height / Math.Max(1, dstH));
                Single cw = dstW * scale;
                Single ch = dstH * scale;
                Single sx = (img.Width - cw) * 0.5f;
                Single sy = (img.Height - ch) * 0.5f;
                canvas.DrawImage(img, new SKRect(sx, sy, sx + cw, sy + ch), new SKRect(dstX, dstY, dstX + dstW, dstY + dstH), sampling, imgPaint);
                break;
            }

            case 4: // ScaledStretch
                canvas.DrawImage(img, new SKRect(0, 0, img.Width, img.Height), new SKRect(dstX, dstY, dstX + dstW, dstY + dstH), sampling, imgPaint);
                break;

            case 5: // OpaqueFit (letterbox)
            {
                fillPaint.Shader = null;
                fillPaint.Color = new SKColor(tintOrBg);
                canvas.DrawRect(dstX, dstY, dstW, dstH, fillPaint);
                Single sc = MathF.Min((Single)dstW / Math.Max(1, img.Width), (Single)dstH / Math.Max(1, img.Height));
                Single fw = img.Width * sc;
                Single fh = img.Height * sc;
                Single ox = dstX + ((dstW - fw) * 0.5f);
                Single oy = dstY + ((dstH - fh) * 0.5f);
                canvas.DrawImage(img, new SKRect(ox, oy, ox + fw, oy + fh), sampling, imgPaint);
                break;
            }

            case 6: // AlphaTinted
            {
                SKColor tint = new((Byte)((tintOrBg >> 16) & 0xFFU), (Byte)((tintOrBg >> 8) & 0xFFU), (Byte)(tintOrBg & 0xFFU), 255);
                using SKColorFilter cf = SKColorFilter.CreateBlendMode(tint, SKBlendMode.SrcIn);
                imgPaint.ColorFilter = cf;
                canvas.DrawImage(img, new SKRect(0, 0, img.Width, img.Height), new SKRect(dstX, dstY, dstX + dstW, dstY + dstH), sampling, imgPaint);
                imgPaint.ColorFilter = null;
                break;
            }

            default:
                _ = srcW; _ = srcH;
                canvas.DrawImage(img, new SKRect(dstX, dstY, dstX + dstW, dstY + dstH), sampling, imgPaint);
                break;
        }
    }

    private void DrawVideoViewport(
        SKCanvas canvas,
        UInt32 mediaId,
        Int32 x,
        Int32 y,
        Int32 w,
        Int32 h,
        Int32 aspectMode,
        Boolean playing,
        SKPaint fillPaint,
        SKPaint imgPaint)
    {
        fillPaint.Shader = null;
        fillPaint.Color = SKColors.Black;
        canvas.DrawRect(x, y, w, h, fillPaint);

        Boolean drewFrame = false;
        _videoEngine?.WithLatestFrame(mediaId, (frame, vw, vh) =>
        {
            if (vw <= 0 || vh <= 0) return;
            SKSamplingOptions sampling = new(SKFilterMode.Linear);
            if (aspectMode == 1)
            {
                // Fill (center-crop cover)
                Single sc = MathF.Min((Single)vw / Math.Max(1, w), (Single)vh / Math.Max(1, h));
                Single cw = w * sc;
                Single ch = h * sc;
                Single sx = (vw - cw) * 0.5f;
                Single sy = (vh - ch) * 0.5f;
                canvas.DrawImage(frame, new SKRect(sx, sy, sx + cw, sy + ch), new SKRect(x, y, x + w, y + h), sampling, imgPaint);
            }
            else if (aspectMode == 2)
            {
                // 16:9 stretch
                canvas.DrawImage(frame, new SKRect(0, 0, vw, vh), new SKRect(x, y, x + w, y + h), sampling, imgPaint);
            }
            else
            {
                // Fit (uniform letterbox)
                Single sc = MathF.Min((Single)w / vw, (Single)h / vh);
                Single fw = vw * sc;
                Single fh = vh * sc;
                Single ox = x + ((w - fw) * 0.5f);
                Single oy = y + ((h - fh) * 0.5f);
                canvas.DrawImage(frame, new SKRect(ox, oy, ox + fw, oy + fh), sampling, imgPaint);
            }

            drewFrame = true;
        });

        if (!drewFrame)
        {
            using SKShader sh = SKShader.CreateLinearGradient(
                new SKPoint(x, y), new SKPoint(x, y + h),
                [new SKColor(0xFF1A1E2B), new SKColor(0xFF0A0D14)], SKShaderTileMode.Clamp);
            fillPaint.Color = SKColors.White;
            fillPaint.Shader = sh;
            canvas.DrawRect(x, y, w, h, fillPaint);
            fillPaint.Shader = null;
        }

        if (!playing)
        {
            Single cx = x + (w * 0.5f);
            Single cy = y + (h * 0.5f);
            fillPaint.Color = new SKColor(0, 0, 0, 155);
            canvas.DrawCircle(cx, cy, 30, fillPaint);
            using SKPath tri = new();
            tri.MoveTo(cx - 8, cy - 12);
            tri.LineTo(cx + 14, cy);
            tri.LineTo(cx - 8, cy + 12);
            tri.Close();
            fillPaint.Color = SKColors.White;
            canvas.DrawPath(tri, fillPaint);
        }
    }

    private (SKPath? Path, SKRect TightBounds) GetOrBuildCenteredGlyphPath(SKTypeface tf, Byte style, Int32 px, Int32 codepoint, SKFont font)
    {
        var key = ((Int32)style, px, codepoint);
        lock (_sync)
        {
            if (_glyphPathCache.TryGetValue(key, out (SKPath Path, SKRect TightBounds) cached))
            {
                return cached;
            }
        }

        UInt16 gid = tf.GetGlyph(codepoint);
        if (gid == 0) return (null, default);
        SKPath? gp = font.GetGlyphPath(gid);
        if (gp is null || gp.IsEmpty)
        {
            gp?.Dispose();
            return (null, default);
        }

        SKRect tb = gp.TightBounds;
        if (tb.Width <= 0.01f || tb.Height <= 0.01f)
        {
            gp.Dispose();
            return (null, default);
        }

        List<SKPath>? evicted = null;
        lock (_sync)
        {
            if (_glyphPathCache.Count >= 512)
            {
                evicted = new List<SKPath>(_glyphPathCache.Count);
                foreach ((SKPath p, _) in _glyphPathCache.Values) evicted.Add(p);
                _glyphPathCache.Clear();
            }

            if (_glyphPathCache.TryGetValue(key, out (SKPath Path, SKRect TightBounds) existing))
            {
                gp.Dispose();
                return existing;
            }

            _glyphPathCache[key] = (gp, tb);
        }

        if (evicted is not null)
        {
            foreach (SKPath p in evicted) p.Dispose();
        }

        return (gp, tb);
    }

    private SKTypeface ResolveTypeface(Byte style, Int32 codepoint)
    {
        lock (_sync)
        {
            Int32 s = style < 8 ? style : 0;
            SKTypeface? tf = _typefaces[s];

            // Match LUMOS FreeType icon fallback chain: Regular FA (3) <-> Solid FA (4) -> Brands FA (5)
            if (tf is not null && s == 3 && tf.GetGlyph(codepoint) == 0 && _typefaces[4] is not null && _typefaces[4]!.GetGlyph(codepoint) != 0)
            {
                return _typefaces[4]!;
            }

            if (tf is not null && s == 4 && tf.GetGlyph(codepoint) == 0 && _typefaces[3] is not null && _typefaces[3]!.GetGlyph(codepoint) != 0)
            {
                return _typefaces[3]!;
            }

            if (tf is not null && (s == 3 || s == 4) && tf.GetGlyph(codepoint) == 0 && _typefaces[5] is not null && _typefaces[5]!.GetGlyph(codepoint) != 0)
            {
                return _typefaces[5]!;
            }

            if (tf is not null) return tf;
            return _typefaces[0] ?? SKTypeface.Default;
        }
    }

    private void LoadCachedFontsFromDisk()
    {
        if (!Directory.Exists(FontCacheDir)) return;
        for (Int32 i = 0; i < 8; i++)
        {
            String path = Path.Combine(FontCacheDir, $"style_{i}.font");
            if (!File.Exists(path)) continue;
            try
            {
                Byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length >= 64)
                {
                    _typefaces[i] = SKTypeface.FromData(SKData.CreateCopy(bytes));
                }
            }
            catch { }
        }
    }

    private unsafe SKImage? GetOrBuildAuraPrismWallpaper(Int32 w, Int32 h, Byte dimAlpha, Boolean isDark)
    {
        if (w <= 0 || h <= 0) return null;
        // Generate at crisp bounded resolution (max 960x540) and let GPU bilinearly upscale smoothly!
        Int32 rw = Math.Min(w, 960);
        Int32 rh = Math.Min(h, 540);
        var key = (rw, rh, dimAlpha, isDark);
        lock (_sync)
        {
            if (_auraWallCache.TryGetValue(key, out SKImage? cached)) return cached;
        }

        ReadOnlySpan<(Single Pos, Byte R, Byte G, Byte B)> stops = isDark
            ? [
                (0.00f, 128,  52, 114),
                (0.14f, 186, 108, 174),
                (0.28f, 152, 134, 198),
                (0.45f, 124, 196, 220),
                (0.60f,  92, 188, 224),
                (0.78f, 134, 152, 214),
                (1.00f,  64, 104, 182)
            ]
            : [
                (0.00f, 236, 206, 232),
                (0.16f, 222, 214, 244),
                (0.32f, 214, 224, 248),
                (0.48f, 194, 234, 246),
                (0.64f, 182, 228, 244),
                (0.82f, 204, 222, 246),
                (1.00f, 174, 204, 238)
            ];

        Int32[] colR = new Int32[rw];
        Int32[] colG = new Int32[rw];
        Int32[] colB = new Int32[rw];
        Single invW = 1.0f / Math.Max(1.0f, rw);
        Single stripeScale = isDark ? 1.0f : 0.65f;
        Int32 minCh = isDark ? 18 : 138;
        Int32 maxCh = isDark ? 245 : 252;
        Int32 maxB = isDark ? 248 : 254;

        for (Int32 sx = 0; sx < rw; sx++)
        {
            Single u = (sx + 0.5f) * invW;
            Int32 seg = 0;
            while (seg + 2 < stops.Length && u > stops[seg + 1].Pos) seg++;
            var a = stops[seg];
            var b = stops[seg + 1];
            Single t = Math.Clamp((u - a.Pos) / Math.Max(0.001f, b.Pos - a.Pos), 0.0f, 1.0f);
            Single stripe = ((MathF.Sin(u * 54.0f) * 14.0f) + (MathF.Sin(u * 138.0f + 0.7f) * 7.0f) + (MathF.Cos(u * 23.0f) * 8.0f)) * stripeScale;
            colR[sx] = Math.Clamp((Int32)MathF.Round(a.R + ((b.R - a.R) * t) + stripe), minCh, maxCh);
            colG[sx] = Math.Clamp((Int32)MathF.Round(a.G + ((b.G - a.G) * t) + stripe), minCh, maxCh);
            colB[sx] = Math.Clamp((Int32)MathF.Round(a.B + ((b.B - a.B) * t) + stripe), isDark ? 24 : 156, maxB);
        }

        UInt32[] px = new UInt32[rw * rh];
        Int32 midH = Math.Max(1, (rh * 52) / 100);
        Int32 botSpan = Math.Max(1, rh - midH);
        Int32 keep = 255 - dimAlpha;
        Int32 dimR = (isDark ? 12 : 240) * dimAlpha;
        Int32 dimG = (isDark ? 15 : 244) * dimAlpha;
        Int32 dimB = (isDark ? 20 : 250) * dimAlpha;
        Single vScale = isDark ? 1.0f : 0.55f;

        for (Int32 sy = 0; sy < rh; sy++)
        {
            Int32 rowOff = sy * rw;
            Single vDeltaR, vDeltaG, vDeltaB;
            if (sy < midH)
            {
                Single vt = sy / (Single)midH;
                vDeltaR = (-16.0f + (38.0f * vt)) * vScale;
                vDeltaG = (-14.0f + (36.0f * vt)) * vScale;
                vDeltaB = (-10.0f + (28.0f * vt)) * vScale;
            }
            else
            {
                Single vt = (sy - midH) / (Single)botSpan;
                vDeltaR = (22.0f - (46.0f * vt)) * vScale;
                vDeltaG = (22.0f - (42.0f * vt)) * vScale;
                vDeltaB = (18.0f - (32.0f * vt)) * vScale;
            }

            Int32 dr = (Int32)MathF.Round(vDeltaR);
            Int32 dg = (Int32)MathF.Round(vDeltaG);
            Int32 db = (Int32)MathF.Round(vDeltaB);
            for (Int32 sx = 0; sx < rw; sx++)
            {
                Int32 r0 = Math.Clamp(colR[sx] + dr, 0, 255);
                Int32 g0 = Math.Clamp(colG[sx] + dg, 0, 255);
                Int32 b0 = Math.Clamp(colB[sx] + db, 0, 255);
                UInt32 r = dimAlpha == 0 ? (UInt32)r0 : (UInt32)(((r0 * keep) + dimR) >> 8);
                UInt32 g = dimAlpha == 0 ? (UInt32)g0 : (UInt32)(((g0 * keep) + dimG) >> 8);
                UInt32 b = dimAlpha == 0 ? (UInt32)b0 : (UInt32)(((b0 * keep) + dimB) >> 8);
                px[rowOff + sx] = 0xFF000000U | (r << 16) | (g << 8) | b;
            }
        }

        SKImage? img;
        fixed (UInt32* ptr = px)
        {
            img = SKImage.FromPixelCopy(new SKImageInfo(rw, rh, SKColorType.Bgra8888, SKAlphaType.Opaque), (IntPtr)ptr, rw * 4);
        }

        if (img is null) return null;
        lock (_sync)
        {
            if (_auraWallCache.Count >= 8)
            {
                foreach (SKImage old in _auraWallCache.Values) old.Dispose();
                _auraWallCache.Clear();
            }

            _auraWallCache[key] = img;
        }

        return img;
    }

    private static void DrawAuraWaveDockVector(
        SKCanvas canvas,
        Int32 x,
        Int32 y,
        Int32 w,
        Int32 h,
        Int32 topOffset,
        Int32 rimH,
        Int32 valleyHalfMilli,
        Boolean isDark,
        SKPaint fillPaint,
        SKPaint strokePaint)
    {
        if (w <= 0 || h <= 0) return;

        // 1. Translucent dock backdrop gradient
        SKColor bgTop = isDark ? new SKColor(20, 25, 32, 148) : new SKColor(244, 247, 252, 166);
        SKColor bgBot = isDark ? new SKColor(10, 13, 18, 218) : new SKColor(228, 234, 244, 234);
        using (SKShader bgShader = SKShader.CreateLinearGradient(new SKPoint(x, y), new SKPoint(x, y + h), [bgTop, bgBot], SKShaderTileMode.Clamp))
        {
            fillPaint.Color = SKColors.White;
            fillPaint.Shader = bgShader;
            fillPaint.IsAntialias = false;
            canvas.DrawRect(x, y, w, h, fillPaint);
            fillPaint.Shader = null;
            fillPaint.IsAntialias = true;
        }

        // 2. Smooth analytical sin^2 valley curve path for crisp GPU antialiasing at any HiDPI scale
        Single clampedHalf = Math.Clamp(valleyHalfMilli / 1000.0f, 0.08f, 0.44f);
        Single valleyDepth = (h * 68) / 100.0f;
        Single uMin = 0.5f - clampedHalf;
        Single uMax = 0.5f + clampedHalf;
        Single xMin = x + (uMin * w);
        Single xMax = x + (uMax * w);
        Single yFlat = y + topOffset;

        using SKPath rimPath = new();
        rimPath.MoveTo(x, yFlat);
        rimPath.LineTo(xMin, yFlat);
        const Int32 Steps = 64;
        for (Int32 i = 1; i <= Steps; i++)
        {
            Single nu = i / (Single)Steps;
            Single px = xMin + (nu * (xMax - xMin));
            Single bell = MathF.Sin(nu * MathF.PI);
            Single py = yFlat + (bell * bell * valleyDepth);
            rimPath.LineTo(px, py);
        }

        rimPath.LineTo(x + w, yFlat);

        // 3. Deeper smoked glass basin fill below the curve
        using SKPath basinPath = new(rimPath);
        basinPath.LineTo(x + w, y + h);
        basinPath.LineTo(x, y + h);
        basinPath.Close();

        SKColor basinTop = isDark ? new SKColor(11, 14, 20, 125) : new SKColor(222, 230, 242, 135);
        SKColor basinBot = isDark ? new SKColor(6, 9, 14, 175) : new SKColor(210, 222, 238, 180);
        using (SKShader basinShader = SKShader.CreateLinearGradient(new SKPoint(x, yFlat), new SKPoint(x, y + h), [basinTop, basinBot], SKShaderTileMode.Clamp))
        {
            fillPaint.Color = SKColors.White;
            fillPaint.Shader = basinShader;
            fillPaint.IsAntialias = true;
            canvas.DrawPath(basinPath, fillPaint);
            fillPaint.Shader = null;
        }

        // 4. Subtle dark drop shadow beneath rim + luminous antialiased rim highlight
        Single strokeW = MathF.Max(1.35f, rimH * 0.9f);
        strokePaint.Shader = null;
        strokePaint.IsAntialias = true;
        strokePaint.StrokeCap = SKStrokeCap.Butt;
        strokePaint.StrokeJoin = SKStrokeJoin.Round;

        canvas.Save();
        canvas.Translate(0, strokeW);
        strokePaint.StrokeWidth = 1.25f;
        strokePaint.Color = isDark ? new SKColor(0, 0, 0, 180) : new SKColor(132, 148, 172, 145);
        canvas.DrawPath(rimPath, strokePaint);
        canvas.Restore();

        strokePaint.StrokeWidth = strokeW;
        strokePaint.Color = isDark ? new SKColor(218, 230, 244, 220) : new SKColor(255, 255, 255, 240);
        canvas.DrawPath(rimPath, strokePaint);
        strokePaint.StrokeCap = SKStrokeCap.Round;
    }

    private static unsafe Boolean DecodeRle32Image(Byte[] payload, Int32 w, Int32 h, UInt32[] dstArgb)
    {
        Int32 srcPos = 0;
        Int32 srcLen = payload.Length;
        fixed (Byte* srcBase = payload)
        fixed (UInt32* dstBase = dstArgb)
        {
            for (Int32 y = 0; y < h; y++)
            {
                UInt32* dstRow = dstBase + (y * w);
                Int32 x = 0;
                while (x < w)
                {
                    if (srcPos >= srcLen) return false;
                    Byte ctrl = srcBase[srcPos++];
                    Int32 count = (ctrl & 0x7F) + 1;
                    if (x + count > w) return false;
                    if ((ctrl & 0x80) != 0)
                    {
                        if (srcPos + 4 > srcLen) return false;
                        UInt32 px = *(UInt32*)(srcBase + srcPos);
                        srcPos += 4;
                        for (Int32 k = 0; k < count; k++) dstRow[x++] = px;
                    }
                    else
                    {
                        Int32 bytes = count * 4;
                        if (srcPos + bytes > srcLen) return false;
                        Buffer.MemoryCopy(srcBase + srcPos, dstRow + x, bytes, bytes);
                        srcPos += bytes;
                        x += count;
                    }
                }
            }
        }

        return true;
    }

    public void DisposeResources()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_sync)
        {
            foreach (SKImage img in _imageCache.Values) img.Dispose();
            _imageCache.Clear();
            _imageLru.Clear();
            foreach (SKImage img in _auraWallCache.Values) img.Dispose();
            _auraWallCache.Clear();
            foreach ((SKPath gp, _) in _glyphPathCache.Values) gp.Dispose();
            _glyphPathCache.Clear();
            for (Int32 i = 0; i < _typefaces.Length; i++)
            {
                _typefaces[i]?.Dispose();
                _typefaces[i] = null;
            }
        }
    }
}
