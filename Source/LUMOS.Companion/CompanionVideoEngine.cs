using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using SkiaSharp;

namespace LUMOS.Companion;

/// <summary>
/// Hardware-accelerated PC video playback engine for LUMOS Companion.
/// Streams compressed media byte ranges directly from the LUMOS device over LD02 via an embedded
/// loopback HTTP/1.1 range server and decodes frames natively with Windows Media Foundation
/// (zero external codec packs or FFmpeg installs required), producing GPU-ready <see cref="SKImage"/>
/// frames synchronized to the device player's play/pause, seek, and speed state.
/// </summary>
internal sealed class CompanionVideoEngine : IDisposable
{
    private const UInt32 MfVersion = 0x00020070U;
    private const UInt32 MfSourceReaderFirstVideoStream = 0xFFFFFFFCU;
    private const UInt32 MfSourceReaderFlagEndOfStream = 0x00000002U;
    private const UInt32 MfSourceReaderFlagStreamTick = 0x00000100U;

    private static readonly Guid GuidEnableVideoProcessing = new(0xfb394f3d, 0xccf1, 0x42ee, 0xbb, 0xb3, 0xf9, 0xb8, 0x45, 0xd5, 0x68, 0x1d);
    private static readonly Guid GuidMtMajorType = new(0x48eba18e, 0xf8c9, 0x4687, 0xbf, 0x11, 0x0a, 0x74, 0xc9, 0xf9, 0x6a, 0x8f);
    private static readonly Guid GuidMtSubtype = new(0xf7e34c9a, 0x42e8, 0x4714, 0xb7, 0x4b, 0xcb, 0x29, 0xd7, 0x2c, 0x35, 0xe5);
    private static readonly Guid GuidMtFrameSize = new(0x1652c33d, 0xd6b2, 0x4012, 0xb8, 0x34, 0x72, 0x03, 0x08, 0x49, 0xa3, 0x7d);
    private static readonly Guid GuidMtDefaultStride = new(0x644b4e48, 0x1e02, 0x4516, 0xb0, 0xeb, 0xc0, 0x1c, 0xa9, 0xd4, 0x9a, 0xc6);
    private static readonly Guid GuidMediaTypeVideo = new(0x73646976, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71);
    private static readonly Guid GuidVideoFormatRgb32 = new(0x00000016, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71);

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariantI8
    {
        [FieldOffset(0)] public UInt16 Vt;
        [FieldOffset(8)] public Int64 HVal;
    }

    [DllImport("mfplat.dll")]
    private static extern Int32 MFStartup(UInt32 version, UInt32 dwFlags);

    [DllImport("mfplat.dll")]
    private static extern Int32 MFShutdown();

    [DllImport("mfplat.dll")]
    private static extern Int32 MFCreateAttributes(out IntPtr ppMFAttributes, UInt32 cInitialSize);

    [DllImport("mfplat.dll")]
    private static extern Int32 MFCreateMediaType(out IntPtr ppMFType);

    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)]
    private static extern Int32 MFCreateSourceReaderFromURL(String pwszURL, IntPtr pAttributes, out IntPtr ppSourceReader);

    private readonly DesktopProtocolClient _client;
    private readonly Object _stateLock = new();
    private readonly Object _frameLock = new();
    private readonly AutoResetEvent _wakeEvent = new(false);

    // Loopback HTTP/1.1 byte-range proxy with 2 MB block cache for instant Media Foundation streaming & seek
    private readonly TcpListener _httpListener;
    private readonly Int32 _httpPort;
    private readonly Thread _httpAcceptThread;
    private readonly ConcurrentDictionary<(UInt32 MediaId, Int64 BlockIdx), Byte[]> _blockCache = new();
    private readonly ConcurrentDictionary<UInt32, Int64> _fileLengthCache = new();
    private const Int32 CacheBlockSize = 256 * 1024;

    private Thread? _decodeThread;
    private volatile Boolean _disposed;
    private Boolean _mfStarted;

    // Desired state updated from OpVideoViewport commands
    private UInt32 _desiredMediaId;
    private String _desiredExt = ".mp4";
    private Boolean _desiredPlaying;
    private Double _desiredPosSec;
    private Single _desiredRate = 1.0f;
    private Int64 _lastSyncUtcMs;
    private Int64 _seekGeneration;

    // Active decoded frame ready for Skia GPU draw
    private SKImage? _currentFrame;
    private UInt32 _currentFrameMediaId;
    private Int32 _videoW;
    private Int32 _videoH;

    public event Action? VideoFrameReady;

    public CompanionVideoEngine(DesktopProtocolClient client)
    {
        _client = client;
        _httpListener = new TcpListener(IPAddress.Loopback, 0);
        _httpListener.Start(16);
        _httpPort = ((IPEndPoint)_httpListener.LocalEndpoint).Port;

        _httpAcceptThread = new Thread(HttpAcceptLoop)
        {
            IsBackground = true,
            Name = "CompanionMediaHttp"
        };
        _httpAcceptThread.Start();

        if (OperatingSystem.IsWindows())
        {
            try
            {
                _mfStarted = MFStartup(MfVersion, 0) >= 0;
            }
            catch
            {
                _mfStarted = false;
            }
        }
    }

    public void SyncViewport(UInt32 mediaId, String ext, Double positionSec, Boolean playing, Single playbackRate)
    {
        if (_disposed || !_mfStarted || mediaId == 0) return;
        Int64 nowMs = Environment.TickCount64;
        Boolean startWorker = false;

        lock (_stateLock)
        {
            Boolean changedMedia = _desiredMediaId != mediaId;
            Double predictedPos = _desiredPlaying
                ? _desiredPosSec + ((nowMs - _lastSyncUtcMs) / 1000.0) * _desiredRate
                : _desiredPosSec;

            if (changedMedia || Math.Abs(positionSec - predictedPos) > 1.35)
            {
                _seekGeneration++;
            }

            _desiredMediaId = mediaId;
            _desiredExt = String.IsNullOrWhiteSpace(ext) ? ".mp4" : ext;
            _desiredPlaying = playing;
            _desiredPosSec = Math.Max(0.0, positionSec);
            _desiredRate = Math.Clamp(playbackRate, 0.25f, 4.0f);
            _lastSyncUtcMs = nowMs;

            if (_decodeThread is null)
            {
                startWorker = true;
                _decodeThread = new Thread(DecodeLoop)
                {
                    IsBackground = true,
                    Name = "CompanionMfDecoder"
                };
            }
        }

        if (startWorker) _decodeThread!.Start();
        _wakeEvent.Set();
    }

    public void StopActivePlayback()
    {
        lock (_stateLock)
        {
            _desiredMediaId = 0;
            _desiredPlaying = false;
            _seekGeneration++;
        }

        _blockCache.Clear();
        _fileLengthCache.Clear();
        ReplaceFrame(null, 0, 0, 0);
        _wakeEvent.Set();
    }

    public SKImage? AcquireFrameSnapshot(UInt32 mediaId, out Int32 vw, out Int32 vh)
    {
        lock (_frameLock)
        {
            if (_currentFrame is null || _currentFrameMediaId != mediaId)
            {
                vw = 0;
                vh = 0;
                return null;
            }

            vw = _videoW;
            vh = _videoH;
            // Caller draws synchronously during Render; hold ref or clone safely via SKImage snapshot
            return _currentFrame;
        }
    }

    public void WithLatestFrame(UInt32 mediaId, Action<SKImage, Int32, Int32> drawAction)
    {
        lock (_frameLock)
        {
            if (_currentFrame is not null && _currentFrameMediaId == mediaId)
            {
                drawAction(_currentFrame, _videoW, _videoH);
            }
        }
    }

    private void ReplaceFrame(SKImage? next, UInt32 mediaId, Int32 w, Int32 h)
    {
        SKImage? old;
        lock (_frameLock)
        {
            old = _currentFrame;
            _currentFrame = next;
            _currentFrameMediaId = mediaId;
            _videoW = w;
            _videoH = h;
        }

        old?.Dispose();
    }

    private void DecodeLoop()
    {
        IntPtr reader = IntPtr.Zero;
        UInt32 activeMediaId = 0;
        Int32 frameW = 0;
        Int32 frameH = 0;
        Int32 defaultStride = 0;
        Int64 lastHandledSeekGen = -1;
        Double lastPtsSec = -1.0;
        Int64 wallOriginMs = 0;
        Double mediaOriginSec = 0.0;
        Byte[]? scratchBgra = null;

        try
        {
            while (!_disposed)
            {
                UInt32 wantMedia;
                String wantExt;
                Boolean wantPlay;
                Double wantPos;
                Single wantRate;
                Int64 wantSeekGen;

                lock (_stateLock)
                {
                    wantMedia = _desiredMediaId;
                    wantExt = _desiredExt;
                    wantPlay = _desiredPlaying;
                    wantPos = _desiredPosSec;
                    wantRate = _desiredRate;
                    wantSeekGen = _seekGeneration;
                }

                if (wantMedia == 0 || !_client.IsConnected)
                {
                    ReleaseCom(ref reader);
                    activeMediaId = 0;
                    _wakeEvent.WaitOne(120);
                    continue;
                }

                // Open or reopen Media Foundation SourceReader when mediaId changes
                if (reader == IntPtr.Zero || activeMediaId != wantMedia)
                {
                    ReleaseCom(ref reader);
                    activeMediaId = wantMedia;
                    lastHandledSeekGen = -1;
                    lastPtsSec = -1.0;

                    String url = $"http://127.0.0.1:{_httpPort}/media/{wantMedia}{wantExt}";
                    if (!TryOpenSourceReader(url, out reader, out frameW, out frameH, out defaultStride))
                    {
                        // Retry gently if file is unavailable or codec unsupported
                        Thread.Sleep(500);
                        continue;
                    }
                }

                // Handle seek requests cleanly
                if (wantSeekGen != lastHandledSeekGen)
                {
                    lastHandledSeekGen = wantSeekGen;
                    SetReaderPosition(reader, wantPos);
                    lastPtsSec = wantPos;
                    mediaOriginSec = wantPos;
                    wallOriginMs = Stopwatch.GetTimestamp();
                    if (ReadAndPublishOneFrame(reader, activeMediaId, frameW, frameH, defaultStride, ref scratchBgra, out Double pts, out _))
                    {
                        lastPtsSec = pts;
                        mediaOriginSec = pts;
                        wallOriginMs = Stopwatch.GetTimestamp();
                    }
                }

                if (!wantPlay)
                {
                    _wakeEvent.WaitOne(80);
                    wallOriginMs = Stopwatch.GetTimestamp();
                    mediaOriginSec = lastPtsSec >= 0 ? lastPtsSec : wantPos;
                    continue;
                }

                if (!ReadAndPublishOneFrame(reader, activeMediaId, frameW, frameH, defaultStride, ref scratchBgra, out Double framePts, out Boolean eof))
                {
                    if (eof)
                    {
                        Thread.Sleep(100);
                    }
                    else
                    {
                        ReleaseCom(ref reader);
                        Thread.Sleep(250);
                    }

                    continue;
                }

                lastPtsSec = framePts;

                // Pace frame presentation to exact playback speed using high-resolution stopwatch
                Double elapsedWallSec = (Stopwatch.GetTimestamp() - wallOriginMs) / (Double)Stopwatch.Frequency;
                Double targetWallSec = (framePts - mediaOriginSec) / Math.Max(0.25, wantRate);
                Double sleepMs = (targetWallSec - elapsedWallSec) * 1000.0;
                if (sleepMs > 2.0 && sleepMs < 500.0)
                {
                    _wakeEvent.WaitOne((Int32)sleepMs);
                }
                else if (sleepMs < -250.0)
                {
                    wallOriginMs = Stopwatch.GetTimestamp();
                    mediaOriginSec = framePts;
                }
            }
        }
        finally
        {
            ReleaseCom(ref reader);
        }
    }

    private static Boolean TryOpenSourceReader(String url, out IntPtr reader, out Int32 width, out Int32 height, out Int32 stride)
    {
        reader = IntPtr.Zero;
        width = 0;
        height = 0;
        stride = 0;

        IntPtr attrs = IntPtr.Zero;
        IntPtr targetMt = IntPtr.Zero;
        IntPtr currentMt = IntPtr.Zero;
        try
        {
            if (MFCreateAttributes(out attrs, 2) < 0 || attrs == IntPtr.Zero) return false;
            Guid gEnable = GuidEnableVideoProcessing;
            _ = AttrSetUInt32(attrs, ref gEnable, 1);

            if (MFCreateSourceReaderFromURL(url, attrs, out reader) < 0 || reader == IntPtr.Zero) return false;

            if (MFCreateMediaType(out targetMt) < 0 || targetMt == IntPtr.Zero)
            {
                ReleaseCom(ref reader);
                return false;
            }

            Guid gMajor = GuidMtMajorType;
            Guid gSub = GuidMtSubtype;
            Guid gVideo = GuidMediaTypeVideo;
            Guid gRgb32 = GuidVideoFormatRgb32;
            _ = AttrSetGuid(targetMt, ref gMajor, ref gVideo);
            _ = AttrSetGuid(targetMt, ref gSub, ref gRgb32);

            if (SourceReaderSetCurrentMediaType(reader, MfSourceReaderFirstVideoStream, IntPtr.Zero, targetMt) < 0)
            {
                ReleaseCom(ref reader);
                return false;
            }

            if (SourceReaderGetCurrentMediaType(reader, MfSourceReaderFirstVideoStream, out currentMt) < 0 || currentMt == IntPtr.Zero)
            {
                ReleaseCom(ref reader);
                return false;
            }

            Guid gFrameSize = GuidMtFrameSize;
            if (AttrGetUInt64(currentMt, ref gFrameSize, out UInt64 packedSize) < 0)
            {
                ReleaseCom(ref reader);
                return false;
            }

            width = (Int32)(packedSize >> 32);
            height = (Int32)(packedSize & 0xFFFFFFFFUL);
            if (width <= 0 || height <= 0 || width > 4096 || height > 2160)
            {
                ReleaseCom(ref reader);
                return false;
            }

            Guid gStride = GuidMtDefaultStride;
            if (AttrGetUInt32(currentMt, ref gStride, out UInt32 rawStride) >= 0)
            {
                stride = unchecked((Int32)rawStride);
            }
            else
            {
                stride = width * 4;
            }

            return true;
        }
        catch
        {
            ReleaseCom(ref reader);
            return false;
        }
        finally
        {
            ReleaseCom(ref currentMt);
            ReleaseCom(ref targetMt);
            ReleaseCom(ref attrs);
        }
    }

    private static void SetReaderPosition(IntPtr reader, Double seconds)
    {
        try
        {
            Guid emptyGuid = Guid.Empty;
            PropVariantI8 pv = new()
            {
                Vt = 20, // VT_I8
                HVal = (Int64)Math.Round(Math.Max(0.0, seconds) * 10_000_000.0)
            };
            _ = SourceReaderSetCurrentPosition(reader, ref emptyGuid, ref pv);
        }
        catch { }
    }

    private unsafe Boolean ReadAndPublishOneFrame(
        IntPtr reader,
        UInt32 mediaId,
        Int32 width,
        Int32 height,
        Int32 defaultStride,
        ref Byte[]? scratchBgra,
        out Double ptsSec,
        out Boolean eof)
    {
        ptsSec = 0.0;
        eof = false;

        for (Int32 tries = 0; tries < 4; tries++)
        {
            IntPtr sample = IntPtr.Zero;
            IntPtr mediaBuf = IntPtr.Zero;
            try
            {
                Int32 hr = SourceReaderReadSample(reader, MfSourceReaderFirstVideoStream, 0, out _, out UInt32 flags, out Int64 ts100Ns, out sample);
                if (hr < 0) return false;
                if ((flags & MfSourceReaderFlagEndOfStream) != 0)
                {
                    eof = true;
                    return false;
                }

                if (sample == IntPtr.Zero || (flags & MfSourceReaderFlagStreamTick) != 0)
                {
                    continue;
                }

                ptsSec = ts100Ns / 10_000_000.0;
                if (SampleConvertToContiguousBuffer(sample, out mediaBuf) < 0 || mediaBuf == IntPtr.Zero)
                {
                    return false;
                }

                if (BufferLock(mediaBuf, out IntPtr dataPtr, out _, out UInt32 curLen) < 0 || dataPtr == IntPtr.Zero)
                {
                    return false;
                }

                try
                {
                    Int32 absStride = Math.Abs(defaultStride);
                    if (absStride < width * 4) absStride = width * 4;
                    Int32 dstRowBytes = width * 4;
                    Int32 dstTotal = dstRowBytes * height;
                    if (curLen < (UInt32)(absStride * height)) return false;

                    if (scratchBgra is null || scratchBgra.Length != dstTotal)
                    {
                        scratchBgra = new Byte[dstTotal];
                    }

                    Boolean bottomUp = defaultStride < 0;
                    Byte* srcBase = (Byte*)dataPtr.ToPointer();
                    fixed (Byte* dstBase = scratchBgra)
                    {
                        for (Int32 y = 0; y < height; y++)
                        {
                            Int32 sy = bottomUp ? (height - 1 - y) : y;
                            UInt32* sRow = (UInt32*)(srcBase + (sy * absStride));
                            UInt32* dRow = (UInt32*)(dstBase + (y * dstRowBytes));
                            for (Int32 x = 0; x < width; x++)
                            {
                                dRow[x] = sRow[x] | 0xFF000000U;
                            }
                        }
                    }

                    SKImageInfo info = new(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
                    SKImage? img;
                    fixed (Byte* p = scratchBgra)
                    {
                        img = SKImage.FromPixelCopy(info, (IntPtr)p, dstRowBytes);
                    }

                    if (img is not null)
                    {
                        ReplaceFrame(img, mediaId, width, height);
                        VideoFrameReady?.Invoke();
                        return true;
                    }
                }
                finally
                {
                    _ = BufferUnlock(mediaBuf);
                }
            }
            finally
            {
                ReleaseCom(ref mediaBuf);
                ReleaseCom(ref sample);
            }
        }

        return false;
    }

    // =========================================================================
    // EMBEDDED LOOPBACK HTTP/1.1 BYTE-RANGE PROXY OVER LD02
    // =========================================================================
    private void HttpAcceptLoop()
    {
        while (!_disposed)
        {
            try
            {
                TcpClient cli = _httpListener.AcceptTcpClient();
                cli.NoDelay = true;
                _ = Task.Run(() => HandleHttpClientAsync(cli));
            }
            catch
            {
                if (_disposed) break;
                Thread.Sleep(50);
            }
        }
    }

    private async Task HandleHttpClientAsync(TcpClient cli)
    {
        using (cli)
        {
            try
            {
                NetworkStream ns = cli.GetStream();
                ns.ReadTimeout = 10000;
                ns.WriteTimeout = 10000;

                Byte[] hdrBuf = new Byte[4096];
                while (!_disposed && cli.Connected)
                {
                    Int32 hdrLen = 0;
                    Int32 headerEnd = -1;
                    while (hdrLen < hdrBuf.Length)
                    {
                        Int32 n = await ns.ReadAsync(hdrBuf.AsMemory(hdrLen, hdrBuf.Length - hdrLen));
                        if (n <= 0) return;
                        hdrLen += n;
                        headerEnd = FindHeaderEnd(hdrBuf, hdrLen);
                        if (headerEnd >= 0) break;
                    }

                    if (headerEnd < 0) return;

                    String reqText = Encoding.ASCII.GetString(hdrBuf, 0, headerEnd);
                    String[] lines = reqText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length == 0) return;

                    String[] parts = lines[0].Split(' ');
                    if (parts.Length < 2) return;
                    String method = parts[0];
                    String path = parts[1];

                    if (!TryParseMediaId(path, out UInt32 mediaId, out String ext))
                    {
                        await WriteSimpleResponseAsync(ns, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        return;
                    }

                    Int64 totalLen = await GetOrFetchFileLengthAsync(mediaId);
                    if (totalLen <= 0)
                    {
                        await WriteSimpleResponseAsync(ns, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        return;
                    }

                    Int64 rangeStart = 0;
                    Int64 rangeEnd = totalLen - 1;
                    Boolean hasRange = false;

                    for (Int32 i = 1; i < lines.Length; i++)
                    {
                        if (lines[i].StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                        {
                            String val = lines[i][6..].Trim();
                            if (val.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                            {
                                String spec = val[6..].Split(',')[0].Trim();
                                Int32 dash = spec.IndexOf('-');
                                if (dash >= 0)
                                {
                                    String s0 = spec[..dash].Trim();
                                    String s1 = spec[(dash + 1)..].Trim();
                                    if (s0.Length > 0 && Int64.TryParse(s0, NumberStyles.Integer, CultureInfo.InvariantCulture, out Int64 rs))
                                    {
                                        rangeStart = Math.Clamp(rs, 0, totalLen - 1);
                                        if (s1.Length > 0 && Int64.TryParse(s1, NumberStyles.Integer, CultureInfo.InvariantCulture, out Int64 re))
                                        {
                                            rangeEnd = Math.Clamp(re, rangeStart, totalLen - 1);
                                        }

                                        hasRange = true;
                                    }
                                }
                            }
                        }
                    }

                    Int64 contentLen = (rangeEnd - rangeStart) + 1;
                    String mime = ResolveVideoMime(ext);
                    StringBuilder sb = new();
                    sb.Append(hasRange ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
                    sb.Append($"Content-Type: {mime}\r\n");
                    sb.Append("Accept-Ranges: bytes\r\n");
                    if (hasRange)
                    {
                        sb.Append($"Content-Range: bytes {rangeStart}-{rangeEnd}/{totalLen}\r\n");
                    }

                    sb.Append($"Content-Length: {contentLen}\r\n");
                    sb.Append("Connection: keep-alive\r\n\r\n");
                    Byte[] respHdr = Encoding.ASCII.GetBytes(sb.ToString());
                    await ns.WriteAsync(respHdr);

                    if (String.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    Int64 cursor = rangeStart;
                    Int64 remaining = contentLen;
                    while (remaining > 0 && !_disposed)
                    {
                        Int64 blockIdx = cursor / CacheBlockSize;
                        Int32 blockOff = (Int32)(cursor % CacheBlockSize);
                        Byte[]? block = await GetOrFetchBlockAsync(mediaId, blockIdx, totalLen);
                        if (block is null || blockOff >= block.Length) return;

                        Int32 toSend = (Int32)Math.Min(remaining, block.Length - blockOff);
                        await ns.WriteAsync(block.AsMemory(blockOff, toSend));
                        cursor += toSend;
                        remaining -= toSend;
                    }
                }
            }
            catch { }
        }
    }

    private async Task<Int64> GetOrFetchFileLengthAsync(UInt32 mediaId)
    {
        if (_fileLengthCache.TryGetValue(mediaId, out Int64 cached) && cached > 0) return cached;
        DesktopProtocolClient.MediaChunkResult? r = await _client.RequestMediaChunkAsync(mediaId, 0, CacheBlockSize);
        if (r is null || r.TotalLength <= 0) return 0;
        _fileLengthCache[mediaId] = r.TotalLength;
        if (r.Data.Length > 0)
        {
            StoreCacheBlock(mediaId, 0, r.Data);
        }

        return r.TotalLength;
    }

    private async Task<Byte[]?> GetOrFetchBlockAsync(UInt32 mediaId, Int64 blockIdx, Int64 totalLen)
    {
        if (_blockCache.TryGetValue((mediaId, blockIdx), out Byte[]? hit)) return hit;

        Int64 offset = blockIdx * CacheBlockSize;
        if (offset >= totalLen) return null;
        Int32 want = (Int32)Math.Min(CacheBlockSize, totalLen - offset);
        DesktopProtocolClient.MediaChunkResult? r = await _client.RequestMediaChunkAsync(mediaId, offset, want);
        if (r is null || r.Data.Length == 0) return null;

        StoreCacheBlock(mediaId, blockIdx, r.Data);
        return r.Data;
    }

    private void StoreCacheBlock(UInt32 mediaId, Int64 blockIdx, Byte[] data)
    {
        if (_blockCache.Count >= 16)
        {
            _blockCache.Clear();
        }

        _blockCache[(mediaId, blockIdx)] = data;
    }

    private static Int32 FindHeaderEnd(Byte[] buf, Int32 len)
    {
        for (Int32 i = 0; i <= len - 4; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static Boolean TryParseMediaId(String path, out UInt32 mediaId, out String ext)
    {
        mediaId = 0;
        ext = ".mp4";
        if (!path.StartsWith("/media/", StringComparison.Ordinal)) return false;
        String tail = path[7..];
        Int32 q = tail.IndexOf('?');
        if (q >= 0) tail = tail[..q];
        Int32 dot = tail.IndexOf('.');
        String idPart = dot >= 0 ? tail[..dot] : tail;
        if (dot >= 0) ext = tail[dot..];
        return UInt32.TryParse(idPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out mediaId);
    }

    private static String ResolveVideoMime(String ext) => ext.ToLowerInvariant() switch
    {
        ".webm" => "video/webm",
        ".mkv" => "video/x-matroska",
        ".mov" => "video/quicktime",
        ".avi" => "video/x-msvideo",
        ".wmv" => "video/x-ms-wmv",
        _ => "video/mp4"
    };

    private static Task WriteSimpleResponseAsync(NetworkStream ns, String text)
    {
        Byte[] bytes = Encoding.ASCII.GetBytes(text);
        return ns.WriteAsync(bytes, 0, bytes.Length);
    }

    // =========================================================================
    // RAW COM VTABLE INVOKERS (SDK-VERIFIED SLOTS FOR MFOBJECTS / MFREADWRITE)
    // =========================================================================
    private static unsafe void ReleaseCom(ref IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return;
        IntPtr p = ptr;
        ptr = IntPtr.Zero;
        try
        {
            void** vtbl = *(void***)p;
            ((delegate* unmanaged[Stdcall]<IntPtr, UInt32>)vtbl[2])(p);
        }
        catch { }
    }

    private static unsafe Int32 AttrGetUInt32(IntPtr obj, ref Guid key, out UInt32 val)
    {
        void** vtbl = *(void***)obj;
        UInt32 v = 0;
        fixed (Guid* pKey = &key)
        {
            Int32 hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, UInt32*, Int32>)vtbl[7])(obj, pKey, &v);
            val = v;
            return hr;
        }
    }

    private static unsafe Int32 AttrGetUInt64(IntPtr obj, ref Guid key, out UInt64 val)
    {
        void** vtbl = *(void***)obj;
        UInt64 v = 0;
        fixed (Guid* pKey = &key)
        {
            Int32 hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, UInt64*, Int32>)vtbl[8])(obj, pKey, &v);
            val = v;
            return hr;
        }
    }

    private static unsafe Int32 AttrSetUInt32(IntPtr obj, ref Guid key, UInt32 val)
    {
        void** vtbl = *(void***)obj;
        fixed (Guid* pKey = &key)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, UInt32, Int32>)vtbl[21])(obj, pKey, val);
        }
    }

    private static unsafe Int32 AttrSetGuid(IntPtr obj, ref Guid key, ref Guid val)
    {
        void** vtbl = *(void***)obj;
        fixed (Guid* pKey = &key)
        fixed (Guid* pVal = &val)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, Int32>)vtbl[24])(obj, pKey, pVal);
        }
    }

    private static unsafe Int32 SourceReaderGetCurrentMediaType(IntPtr reader, UInt32 streamIdx, out IntPtr mediaType)
    {
        void** vtbl = *(void***)reader;
        IntPtr mt = IntPtr.Zero;
        Int32 hr = ((delegate* unmanaged[Stdcall]<IntPtr, UInt32, IntPtr*, Int32>)vtbl[6])(reader, streamIdx, &mt);
        mediaType = mt;
        return hr;
    }

    private static unsafe Int32 SourceReaderSetCurrentMediaType(IntPtr reader, UInt32 streamIdx, IntPtr reserved, IntPtr mediaType)
    {
        void** vtbl = *(void***)reader;
        return ((delegate* unmanaged[Stdcall]<IntPtr, UInt32, IntPtr, IntPtr, Int32>)vtbl[7])(reader, streamIdx, reserved, mediaType);
    }

    private static unsafe Int32 SourceReaderSetCurrentPosition(IntPtr reader, ref Guid timeFmt, ref PropVariantI8 pos)
    {
        void** vtbl = *(void***)reader;
        fixed (Guid* pFmt = &timeFmt)
        fixed (PropVariantI8* pPos = &pos)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, PropVariantI8*, Int32>)vtbl[8])(reader, pFmt, pPos);
        }
    }

    private static unsafe Int32 SourceReaderReadSample(
        IntPtr reader,
        UInt32 streamIdx,
        UInt32 controlFlags,
        out UInt32 actualStreamIdx,
        out UInt32 streamFlags,
        out Int64 timestamp,
        out IntPtr sample)
    {
        void** vtbl = *(void***)reader;
        UInt32 aIdx = 0;
        UInt32 sFlags = 0;
        Int64 ts = 0;
        IntPtr s = IntPtr.Zero;
        Int32 hr = ((delegate* unmanaged[Stdcall]<IntPtr, UInt32, UInt32, UInt32*, UInt32*, Int64*, IntPtr*, Int32>)vtbl[9])(
            reader, streamIdx, controlFlags, &aIdx, &sFlags, &ts, &s);
        actualStreamIdx = aIdx;
        streamFlags = sFlags;
        timestamp = ts;
        sample = s;
        return hr;
    }

    private static unsafe Int32 SampleConvertToContiguousBuffer(IntPtr sample, out IntPtr buffer)
    {
        void** vtbl = *(void***)sample;
        IntPtr b = IntPtr.Zero;
        Int32 hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, Int32>)vtbl[41])(sample, &b);
        buffer = b;
        return hr;
    }

    private static unsafe Int32 BufferLock(IntPtr buffer, out IntPtr dataPtr, out UInt32 maxLen, out UInt32 curLen)
    {
        void** vtbl = *(void***)buffer;
        IntPtr p = IntPtr.Zero;
        UInt32 ml = 0;
        UInt32 cl = 0;
        Int32 hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, UInt32*, UInt32*, Int32>)vtbl[3])(buffer, &p, &ml, &cl);
        dataPtr = p;
        maxLen = ml;
        curLen = cl;
        return hr;
    }

    private static unsafe Int32 BufferUnlock(IntPtr buffer)
    {
        void** vtbl = *(void***)buffer;
        return ((delegate* unmanaged[Stdcall]<IntPtr, Int32>)vtbl[4])(buffer);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _wakeEvent.Set();
        try { _httpListener.Stop(); } catch { }
        try { _decodeThread?.Join(500); } catch { }
        ReplaceFrame(null, 0, 0, 0);
        if (_mfStarted)
        {
            _mfStarted = false;
            try { _ = MFShutdown(); } catch { }
        }

        try { _wakeEvent.Dispose(); } catch { }
    }
}
