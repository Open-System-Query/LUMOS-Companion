using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace LUMOS.Companion;

internal enum DesktopInputKind : Byte
{
    PointerMove = 1,
    PointerDown = 2,
    PointerUp = 3,
    PointerWheel = 4,
    KeyDown = 5,
    KeyUp = 6,
    TextChar = 7,
    SuperKeyDown = 8,
    SuperKeyUp = 9
}

internal enum DesktopKey : Int32
{
    None = 0,
    Escape = 1,
    Enter = 2,
    Backspace = 3,
    Tab = 4,
    Delete = 5,
    Left = 6,
    Right = 7,
    Up = 8,
    Down = 9,
    Home = 10,
    End = 11,
    PageUp = 12,
    PageDown = 13,
    Space = 14,
    Super = 15,
    F11 = 31,
    KeyA = 65,
    KeyC = 67,
    KeyV = 86,
    KeyX = 88
}

[Flags]
internal enum DesktopModifiers : Byte
{
    None = 0,
    Shift = 1,
    Ctrl = 2,
    Alt = 4,
    Super = 8
}

/// <summary>
/// Cross-platform LD01 USB/network display client connecting to a LUMOS device on TCP port 2326.
/// Automatically discovers USB CDC NCM link-local (169.254.42.1) and static (172.16.42.1) endpoints,
/// decodes lossless RLE32, raw BGRA32, and Deflate dirty-rectangle frames, synchronizes the shared
/// clipboard (text and PNG images), relays screen-reader announcements, and streams mouse, keyboard,
/// and Super key input.
/// </summary>
internal sealed class DesktopProtocolClient : IDisposable
{
    public const Int32 DefaultPort = 2326;
    /// <summary>
    /// RFC 3927 link-local (APIPA) address assigned to the device's USB CDC NCM interface (<c>usb0:ll</c>)
    /// by LUMOS (<c>LumosDesktopProtocol.DefaultUsbLinkLocalIp</c>) so Windows, macOS, and Linux hosts
    /// auto-connect over USB without needing DHCP or manual IP configuration.
    /// </summary>
    public const String DefaultUsbLinkLocalHost = "169.254.42.1";
    /// <summary>
    /// Conventional static private USB gadget address configured on the device's primary <c>usb0</c>
    /// interface (<c>172.16.42.0/24</c>) by the Linux initramfs for hosts with static USB networking.
    /// </summary>
    public const String DefaultUsbStaticHost = "172.16.42.1";
    public const Byte ClipboardText = 1;
    public const Byte ClipboardImagePng = 2;

    public const Byte ImageCodecRawBgra32 = 0;
    public const Byte ImageCodecRle32 = 1;
    public const Byte ImageCodecJpeg = 2;
    public const Byte ImageCodecPng = 3;

    public const Byte ImageFlagVolatile = 1;
    public const Byte ImageFlagStraightAlpha = 2;

    public sealed record MediaChunkResult(Byte Status, Int64 TotalLength, Byte[] Data);

    private const UInt32 Magic = 0x3130444CU;
    private const Byte MsgHello = 0x01;
    private const Byte MsgInput = 0x02;
    private const Byte MsgResize = 0x03;
    private const Byte MsgPing = 0x04;
    private const Byte MsgClipboardToDevice = 0x05;
    private const Byte MsgAudioControl = 0x06;
    private const Byte MsgFontRequest = 0x07;
    private const Byte MsgMediaFileRequest = 0x08;

    private const Byte MsgFrameDelta = 0x10;
    private const Byte MsgStatus = 0x11;
    private const Byte MsgPong = 0x12;
    private const Byte MsgClipboardToHost = 0x13;
    private const Byte MsgAccessibility = 0x14;
    private const Byte MsgAudioPcm = 0x15;
    private const Byte MsgAudioState = 0x16;
    private const Byte MsgDisplayList = 0x17;
    private const Byte MsgFontAsset = 0x18;
    private const Byte MsgImageAsset = 0x19;
    private const Byte MsgMediaChunk = 0x1A;

    private const Byte CapVectorDisplayList = 0x01;
    private const Byte CapFontCache = 0x02;
    private const Byte CapImageCache = 0x04;
    private const Byte CapVideoPassthrough = 0x08;
    private const Byte CapJpegImageCodec = 0x10;
    private const Byte CapAllLd02 = CapVectorDisplayList | CapFontCache | CapImageCache | CapVideoPassthrough | CapJpegImageCodec;

    private const Byte AudioFlagForward = 1;
    private const Byte AudioFlagDuckSpeaker = 2;
    private const Byte PixelFormatBgra32 = 0;
    private const Byte PixelFormatRgb565 = 1;
    private const Byte FlagDeflate = 1;
    private const Byte FlagRle32 = 4;

    private readonly Object _sendLock = new();
    private readonly Object _frameLock = new();
    private readonly ConcurrentQueue<Byte[]> _sendQueue = new();
    private readonly AutoResetEvent _sendReady = new(false);
    private readonly ConcurrentDictionary<UInt32, TaskCompletionSource<MediaChunkResult?>> _pendingMedia = new();
    private readonly Int32 _port;
    private Int32 _nextMediaReqId;

    private String? _preferredHost;
    private Int32 _desiredW = 1280;
    private Int32 _desiredH = 720;
    private Int32 _desiredScalePct = 100;

    private TcpClient? _client;
    private NetworkStream? _stream;
    private Thread? _worker;
    private Thread? _senderThread;
    private volatile Boolean _disposed;
    private volatile Boolean _connected;
    private volatile Boolean _audioForwardEnabled;
    private volatile Boolean _duckPhoneSpeaker = true;
    private String _connectedHost = String.Empty;

    private UInt32[] _frameArgb = [];
    private Byte[] _rxPayloadBuf = [];
    private Int32 _frameW;
    private Int32 _frameH;

    public Boolean IsConnected => _connected;
    public Boolean AudioForwardEnabled => _audioForwardEnabled;
    public Boolean DuckPhoneSpeaker => _duckPhoneSpeaker;
    public String ConnectedHost => _connectedHost;
    public Int32 FrameWidth => _frameW;
    public Int32 FrameHeight => _frameH;

    public event Action<Boolean, String>? ConnectionChanged;
    public event Action<Int32, Int32>? FrameUpdated;
    public event Action<Int32, Int32, Byte[]>? DisplayListReceived;
    public event Action<Byte, Byte[]>? FontAssetReceived;
    public event Action<UInt64, Int32, Int32, Byte, Byte, Byte[]>? ImageAssetReceived;
    public event Action<Boolean, Byte, Int32>? StatusUpdated;
    public event Action<Byte, Byte[]>? ClipboardReceived;
    public event Action<String>? AccessibilityAnnouncement;
    public event Action<Byte[]>? AudioPcmReceived;
    public event Action<Boolean, Boolean>? RemoteAudioStateReceived;

    public DesktopProtocolClient(String? preferredHost = null, Int32 port = DefaultPort)
    {
        _preferredHost = String.IsNullOrWhiteSpace(preferredHost) ? null : preferredHost.Trim();
        _port = port;
    }

    public void Start(Int32 width, Int32 height, Int32 scalePct = 100)
    {
        _desiredW = Math.Clamp(width, 640, 3840);
        _desiredH = Math.Clamp(height, 360, 2160);
        _desiredScalePct = Math.Clamp(scalePct, 75, 250);
        if (_worker is not null) return;

        _worker = new Thread(RunLoop)
        {
            IsBackground = true,
            Name = "LumosDesktopClient"
        };
        _worker.Start();

        _senderThread = new Thread(SendLoop)
        {
            IsBackground = true,
            Name = "LumosDesktopClientSender"
        };
        _senderThread.Start();
    }

    public void SetPreferredHost(String? host)
    {
        _preferredHost = String.IsNullOrWhiteSpace(host) ? null : host.Trim();
        DisconnectActive();
    }

    public void SendResize(Int32 width, Int32 height, Int32 scalePct = 100)
    {
        _desiredW = Math.Clamp(width, 640, 3840);
        _desiredH = Math.Clamp(height, 360, 2160);
        _desiredScalePct = Math.Clamp(scalePct, 75, 250);
        if (!_connected) return;

        Byte[] pkt = new Byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(0, 4), Magic);
        pkt[4] = MsgResize;
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(6, 2), (UInt16)_desiredW);
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(8, 2), (UInt16)_desiredH);
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(10, 2), (UInt16)_desiredScalePct);
        WritePacket(pkt);
    }

    public void SendInput(DesktopInputKind kind, Int32 x, Int32 y, Int32 button, Int32 deltaOrKey, DesktopModifiers mods = DesktopModifiers.None)
    {
        if (!_connected) return;
        Byte[] pkt = new Byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(0, 4), Magic);
        pkt[4] = MsgInput;
        pkt[5] = (Byte)kind;
        pkt[6] = (Byte)((button & 0x0F) | (((Byte)mods & 0x0F) << 4));
        BinaryPrimitives.WriteInt16LittleEndian(pkt.AsSpan(8, 2), (Int16)Math.Clamp(x, -32768, 32767));
        BinaryPrimitives.WriteInt16LittleEndian(pkt.AsSpan(10, 2), (Int16)Math.Clamp(y, -32768, 32767));
        BinaryPrimitives.WriteInt32LittleEndian(pkt.AsSpan(12, 4), deltaOrKey);
        WritePacket(pkt);
    }

    public void SendClipboard(Byte kind, Byte[] payload)
    {
        if (!_connected || payload.Length == 0 || payload.Length > 16 * 1024 * 1024) return;
        Byte[] hdr = new Byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0, 4), Magic);
        hdr[4] = MsgClipboardToDevice;
        hdr[5] = kind;
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(8, 4), payload.Length);

        lock (_sendLock)
        {
            NetworkStream? ns = _stream;
            if (ns is null || !_connected) return;
            try
            {
                ns.Write(hdr, 0, hdr.Length);
                ns.Write(payload, 0, payload.Length);
            }
            catch
            {
                DisconnectActiveLocked();
            }
        }
    }

    public void SendAudioControl(Boolean forwardEnabled, Boolean duckPhoneSpeaker)
    {
        _audioForwardEnabled = forwardEnabled;
        _duckPhoneSpeaker = duckPhoneSpeaker;
        if (!_connected) return;

        Byte[] pkt = new Byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(0, 4), Magic);
        pkt[4] = MsgAudioControl;
        Byte flags = 0;
        if (forwardEnabled) flags |= AudioFlagForward;
        if (duckPhoneSpeaker) flags |= AudioFlagDuckSpeaker;
        pkt[5] = flags;
        BinaryPrimitives.WriteInt32LittleEndian(pkt.AsSpan(8, 4), 48000);
        WritePacket(pkt);
    }

    public void SendFontRequest(Byte missingStyleMask)
    {
        if (!_connected || missingStyleMask == 0) return;
        Byte[] pkt = new Byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(0, 4), Magic);
        pkt[4] = MsgFontRequest;
        pkt[5] = missingStyleMask;
        WritePacket(pkt);
    }

    public async Task<MediaChunkResult?> RequestMediaChunkAsync(UInt32 mediaId, Int64 byteOffset, Int32 byteLen)
    {
        if (!_connected || _disposed || mediaId == 0 || byteLen <= 0) return null;

        UInt32 reqId = (UInt32)Interlocked.Increment(ref _nextMediaReqId);
        TaskCompletionSource<MediaChunkResult?> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingMedia[reqId] = tcs;

        Byte[] pkt = new Byte[28];
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(0, 4), Magic);
        pkt[4] = MsgMediaFileRequest;
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(8, 4), reqId);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(12, 4), mediaId);
        BinaryPrimitives.WriteInt64LittleEndian(pkt.AsSpan(16, 8), byteOffset);
        BinaryPrimitives.WriteInt32LittleEndian(pkt.AsSpan(24, 4), Math.Clamp(byteLen, 1, 512 * 1024));
        WritePacket(pkt);

        try
        {
            Task done = await Task.WhenAny(tcs.Task, Task.Delay(5000));
            if (done == tcs.Task)
            {
                return await tcs.Task;
            }
        }
        catch { }
        finally
        {
            _pendingMedia.TryRemove(reqId, out _);
        }

        return null;
    }

    public unsafe Boolean CopyFrameTo(IntPtr dstAddress, Int32 dstRowBytes, Int32 expectedW, Int32 expectedH)
    {
        lock (_frameLock)
        {
            if (_frameW != expectedW || _frameH != expectedH || _frameArgb.Length < expectedW * expectedH)
            {
                return false;
            }

            Int32 rowBytes = expectedW * 4;
            fixed (UInt32* srcBase = _frameArgb)
            {
                Byte* dstBase = (Byte*)dstAddress.ToPointer();
                if (dstRowBytes == rowBytes)
                {
                    Int64 totalBytes = (Int64)rowBytes * expectedH;
                    Buffer.MemoryCopy(srcBase, dstBase, totalBytes, totalBytes);
                }
                else
                {
                    for (Int32 y = 0; y < expectedH; y++)
                    {
                        Buffer.MemoryCopy(srcBase + (y * expectedW), dstBase + (y * dstRowBytes), dstRowBytes, rowBytes);
                    }
                }
            }

            return true;
        }
    }

    private void WritePacket(Byte[] pkt)
    {
        if (!_connected || _disposed) return;
        // Drop stale PointerMove packets if outbound queue backs up so input stays instant and UI never blocks
        if (_sendQueue.Count >= 64 && pkt.Length == 16 && pkt[4] == MsgInput && pkt[5] == (Byte)DesktopInputKind.PointerMove)
        {
            return;
        }

        _sendQueue.Enqueue(pkt);
        _sendReady.Set();
    }

    private void SendLoop()
    {
        while (!_disposed)
        {
            _sendReady.WaitOne(200);
            if (_disposed) break;
            if (!_connected)
            {
                while (_sendQueue.TryDequeue(out _)) { }
                continue;
            }

            while (!_disposed && _connected && _sendQueue.TryDequeue(out Byte[]? pkt))
            {
                // Coalesce consecutive PointerMove packets queued while previous TCP write was in flight
                if (pkt.Length == 16 && pkt[4] == MsgInput && pkt[5] == (Byte)DesktopInputKind.PointerMove)
                {
                    while (_sendQueue.TryPeek(out Byte[]? next) && next.Length == 16 && next[4] == MsgInput && next[5] == (Byte)DesktopInputKind.PointerMove)
                    {
                        if (_sendQueue.TryDequeue(out Byte[]? newer)) pkt = newer;
                    }
                }

                lock (_sendLock)
                {
                    NetworkStream? ns = _stream;
                    if (ns is null || !_connected) break;
                    try
                    {
                        ns.Write(pkt, 0, pkt.Length);
                    }
                    catch
                    {
                        DisconnectActiveLocked();
                        break;
                    }
                }
            }
        }
    }

    private void RunLoop()
    {
        while (!_disposed)
        {
            List<String> candidates = BuildCandidateHosts();
            // Probe candidate endpoints sequentially ordered by active host NIC subnet so we never
            // open two simultaneous sockets to the same device (169.254.42.1 and 172.16.42.1 are
            // both bound on the phone's usb0 interface, so parallel probing would self-preempt).
            Boolean connectedAny = false;
            foreach (String host in candidates)
            {
                if (_disposed) break;
                TcpClient? client = TryConnect(host, _port, timeoutMs: 850);
                if (client is not null)
                {
                    connectedAny = true;
                    RunConnectedSession(client, host);
                    break;
                }
            }

            if (!connectedAny && !_disposed)
            {
                Thread.Sleep(350);
            }
        }
    }

    private List<String> BuildCandidateHosts()
    {
        List<String> list = [];
        String? pref = _preferredHost;
        if (!String.IsNullOrWhiteSpace(pref))
        {
            list.Add(pref);
        }

        Boolean hasLinkLocal = false;
        Boolean hasStaticUsb = false;
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation addr in nic.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    Byte[] b = addr.Address.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254) hasLinkLocal = true;
                    else if (b[0] == 172 && b[1] == 16 && b[2] == 42) hasStaticUsb = true;
                }
            }
        }
        catch { }

        if (hasLinkLocal && !list.Contains(DefaultUsbLinkLocalHost, StringComparer.Ordinal))
        {
            list.Add(DefaultUsbLinkLocalHost);
        }

        if (hasStaticUsb && !list.Contains(DefaultUsbStaticHost, StringComparer.Ordinal))
        {
            list.Add(DefaultUsbStaticHost);
        }

        if (!list.Contains(DefaultUsbLinkLocalHost, StringComparer.Ordinal)) list.Add(DefaultUsbLinkLocalHost);
        if (!list.Contains(DefaultUsbStaticHost, StringComparer.Ordinal)) list.Add(DefaultUsbStaticHost);
        return list;
    }

    private static TcpClient? TryConnect(String host, Int32 port, Int32 timeoutMs)
    {
        TcpClient client = new();
        try
        {
            IAsyncResult ar = client.BeginConnect(host, port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
            {
                client.Close();
                return null;
            }

            client.EndConnect(ar);
            client.NoDelay = true;
            client.ReceiveBufferSize = 512 * 1024;
            client.SendBufferSize = 128 * 1024;
            client.SendTimeout = 2500;
            try
            {
                client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 3);
                client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 1);
                client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
            }
            catch { }

            return client;
        }
        catch
        {
            client.Close();
            return null;
        }
    }

    private void RunConnectedSession(TcpClient client, String host)
    {
        lock (_sendLock)
        {
            _client = client;
            _stream = client.GetStream();
            _connectedHost = host;
            _connected = true;
        }

        ConnectionChanged?.Invoke(true, host);

        using CancellationTokenSource pingCts = new();
        _ = Task.Run(async () =>
        {
            Byte[] pingPkt = new Byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(pingPkt.AsSpan(0, 4), Magic);
            pingPkt[4] = MsgPing;
            while (!pingCts.IsCancellationRequested && _connected && !_disposed)
            {
                try { await Task.Delay(2500, pingCts.Token); } catch { break; }
                if (_connected && !pingCts.IsCancellationRequested)
                {
                    WritePacket(pingPkt);
                }
            }
        });

        try
        {
            Byte[] hello = new Byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(hello.AsSpan(0, 4), Magic);
            hello[4] = MsgHello;
            hello[5] = CapAllLd02;
            BinaryPrimitives.WriteUInt16LittleEndian(hello.AsSpan(6, 2), (UInt16)_desiredW);
            BinaryPrimitives.WriteUInt16LittleEndian(hello.AsSpan(8, 2), (UInt16)_desiredH);
            BinaryPrimitives.WriteUInt16LittleEndian(hello.AsSpan(10, 2), (UInt16)_desiredScalePct);
            WritePacket(hello);
            if (_audioForwardEnabled)
            {
                SendAudioControl(true, _duckPhoneSpeaker);
            }

            NetworkStream ns = client.GetStream();
            Byte[] hdr = new Byte[24];
            while (!_disposed && _connected)
            {
                if (!ReadExact(ns, hdr, 0, 5)) break;
                if (BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0, 4)) != Magic) break;

                Byte msgType = hdr[4];
                if (msgType == MsgDisplayList)
                {
                    if (!ReadExact(ns, hdr, 5, 11)) break;
                    Byte flags = hdr[5];
                    Int32 canvasW = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(8, 2));
                    Int32 canvasH = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(10, 2));
                    Int32 payloadLen = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(12, 4));
                    if (payloadLen <= 0 || payloadLen > 16 * 1024 * 1024 || canvasW < 320 || canvasH < 240) break;

                    Byte[] rawPayload = new Byte[payloadLen];
                    if (!ReadExact(ns, rawPayload, 0, payloadLen)) break;

                    Byte[] ops;
                    if ((flags & FlagDeflate) != 0)
                    {
                        using MemoryStream ms = new(rawPayload);
                        using DeflateStream ds = new(ms, CompressionMode.Decompress);
                        using MemoryStream outMs = new(payloadLen * 3);
                        ds.CopyTo(outMs);
                        ops = outMs.ToArray();
                    }
                    else
                    {
                        ops = rawPayload;
                    }

                    DisplayListReceived?.Invoke(canvasW, canvasH, ops);
                }
                else if (msgType == MsgFontAsset)
                {
                    if (!ReadExact(ns, hdr, 5, 7)) break;
                    Byte style = hdr[5];
                    Int32 fontLen = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(8, 4));
                    if (fontLen <= 0 || fontLen > 8 * 1024 * 1024) break;
                    Byte[] fontBuf = new Byte[fontLen];
                    if (!ReadExact(ns, fontBuf, 0, fontLen)) break;
                    FontAssetReceived?.Invoke(style, fontBuf);
                }
                else if (msgType == MsgImageAsset)
                {
                    if (!ReadExact(ns, hdr, 5, 19)) break;
                    Byte codec = hdr[5];
                    Byte flags = hdr[6];
                    UInt64 imageId = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(8, 8));
                    Int32 imgW = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(16, 2));
                    Int32 imgH = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(18, 2));
                    Int32 payloadLen = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(20, 4));
                    if (payloadLen <= 0 || payloadLen > 32 * 1024 * 1024 || imgW <= 0 || imgH <= 0) break;
                    Byte[] imgPayload = new Byte[payloadLen];
                    if (!ReadExact(ns, imgPayload, 0, payloadLen)) break;
                    ImageAssetReceived?.Invoke(imageId, imgW, imgH, codec, flags, imgPayload);
                }
                else if (msgType == MsgMediaChunk)
                {
                    if (!ReadExact(ns, hdr, 5, 19)) break;
                    Byte status = hdr[5];
                    UInt32 reqId = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(8, 4));
                    Int64 totalLen = BinaryPrimitives.ReadInt64LittleEndian(hdr.AsSpan(12, 8));
                    Int32 chunkLen = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(20, 4));
                    if (chunkLen < 0 || chunkLen > 2 * 1024 * 1024) break;
                    Byte[] chunkBuf = chunkLen > 0 ? new Byte[chunkLen] : [];
                    if (chunkLen > 0 && !ReadExact(ns, chunkBuf, 0, chunkLen)) break;
                    if (_pendingMedia.TryRemove(reqId, out TaskCompletionSource<MediaChunkResult?>? tcs))
                    {
                        tcs.TrySetResult(new MediaChunkResult(status, totalLen, chunkBuf));
                    }
                }
                else if (msgType == MsgFrameDelta)
                {
                    if (!ReadExact(ns, hdr, 5, 19)) break;
                    Byte fmt = hdr[5];
                    Byte flags = hdr[6];
                    Int32 fullW = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(8, 2));
                    Int32 fullH = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(10, 2));
                    Int32 dx = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(12, 2));
                    Int32 dy = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(14, 2));
                    Int32 dw = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(16, 2));
                    Int32 dh = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(18, 2));
                    Int32 payloadLen = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(20, 4));
                    if (payloadLen <= 0 || payloadLen > 32 * 1024 * 1024 || fullW < 320 || fullH < 240) break;

                    if (_rxPayloadBuf.Length < payloadLen)
                    {
                        _rxPayloadBuf = new Byte[Math.Max(payloadLen, 256 * 1024)];
                    }

                    if (!ReadExact(ns, _rxPayloadBuf, 0, payloadLen)) break;

                    if (ApplyDeltaFrame(fullW, fullH, dx, dy, dw, dh, fmt, flags, _rxPayloadBuf, payloadLen))
                    {
                        FrameUpdated?.Invoke(fullW, fullH);
                    }
                }
                else if (msgType == MsgStatus)
                {
                    if (!ReadExact(ns, hdr, 5, 7)) break;
                    Boolean locked = hdr[5] != 0;
                    Byte mode = hdr[6];
                    Int32 openCount = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(8, 2));
                    StatusUpdated?.Invoke(locked, mode, openCount);
                }
                else if (msgType == MsgClipboardToHost)
                {
                    if (!ReadExact(ns, hdr, 5, 7)) break;
                    Byte clipKind = hdr[5];
                    Int32 clipLen = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(8, 4));
                    if (clipLen <= 0 || clipLen > 16 * 1024 * 1024) break;
                    Byte[] clipBuf = new Byte[clipLen];
                    if (!ReadExact(ns, clipBuf, 0, clipLen)) break;
                    ClipboardReceived?.Invoke(clipKind, clipBuf);
                }
                else if (msgType == MsgAccessibility)
                {
                    if (!ReadExact(ns, hdr, 5, 7)) break;
                    Int32 textLen = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(8, 4));
                    if (textLen <= 0 || textLen > 64 * 1024) break;
                    Byte[] textBuf = new Byte[textLen];
                    if (!ReadExact(ns, textBuf, 0, textLen)) break;
                    String announcement = Encoding.UTF8.GetString(textBuf);
                    if (!String.IsNullOrWhiteSpace(announcement))
                    {
                        AccessibilityAnnouncement?.Invoke(announcement);
                    }
                }
                else if (msgType == MsgAudioPcm)
                {
                    if (!ReadExact(ns, hdr, 5, 7)) break;
                    Int32 pcmLen = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(8, 4));
                    if (pcmLen <= 0 || pcmLen > 65536) break;
                    Byte[] pcmBuf = new Byte[pcmLen];
                    if (!ReadExact(ns, pcmBuf, 0, pcmLen)) break;
                    AudioPcmReceived?.Invoke(pcmBuf);
                }
                else if (msgType == MsgAudioState)
                {
                    if (!ReadExact(ns, hdr, 5, 7)) break;
                    Byte flags = hdr[5];
                    Boolean fwd = (flags & AudioFlagForward) != 0;
                    Boolean duck = (flags & AudioFlagDuckSpeaker) != 0;
                    _audioForwardEnabled = fwd;
                    _duckPhoneSpeaker = duck;
                    RemoteAudioStateReceived?.Invoke(fwd, duck);
                }
                else if (msgType == MsgPong)
                {
                    if (!ReadExact(ns, hdr, 5, 3)) break;
                }
                else
                {
                    break;
                }
            }
        }
        catch { }
        finally
        {
            try { pingCts.Cancel(); } catch { }
            foreach (var kv in _pendingMedia)
            {
                if (_pendingMedia.TryRemove(kv.Key, out var tcs)) tcs.TrySetResult(null);
            }

            DisconnectActive();
            ConnectionChanged?.Invoke(false, String.Empty);
        }
    }

    private unsafe Boolean ApplyDeltaFrame(Int32 fullW, Int32 fullH, Int32 dx, Int32 dy, Int32 dw, Int32 dh, Byte fmt, Byte flags, Byte[] payload, Int32 payloadLen)
    {
        if (dw <= 0 || dh <= 0 || dx + dw > fullW || dy + dh > fullH) return false;

        // Ultra-fast single-pass lossless RLE32 BGRA32 path (zero intermediate buffer allocations!)
        if ((flags & FlagRle32) != 0 && fmt == PixelFormatBgra32)
        {
            lock (_frameLock)
            {
                if (_frameW != fullW || _frameH != fullH || _frameArgb.Length != fullW * fullH)
                {
                    _frameW = fullW;
                    _frameH = fullH;
                    _frameArgb = new UInt32[fullW * fullH];
                }

                Int32 srcPos = 0;
                Int32 srcLen = payloadLen;
                fixed (Byte* srcBase = payload)
                fixed (UInt32* dstBase = _frameArgb)
                {
                    for (Int32 y = dy; y < dy + dh; y++)
                    {
                        UInt32* dstRow = dstBase + (y * fullW) + dx;
                        Int32 x = 0;
                        while (x < dw)
                        {
                            if (srcPos >= srcLen) return false;
                            Byte ctrl = srcBase[srcPos++];
                            Int32 count = (ctrl & 0x7F) + 1;
                            if (x + count > dw) return false;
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
            }

            return true;
        }

        Int32 bpp = fmt == PixelFormatRgb565 ? 2 : 4;
        Int32 expectedBytes = dw * dh * bpp;
        Byte[] raw;

        if ((flags & FlagDeflate) != 0)
        {
            raw = new Byte[expectedBytes];
            try
            {
                using MemoryStream ms = new(payload, 0, payloadLen, writable: false);
                using DeflateStream ds = new(ms, CompressionMode.Decompress);
                Int32 got = 0;
                while (got < expectedBytes)
                {
                    Int32 n = ds.Read(raw, got, expectedBytes - got);
                    if (n <= 0) break;
                    got += n;
                }

                if (got < expectedBytes) return false;
            }
            catch
            {
                return false;
            }
        }
        else
        {
            if (payloadLen < expectedBytes) return false;
            raw = payload;
        }

        lock (_frameLock)
        {
            if (_frameW != fullW || _frameH != fullH || _frameArgb.Length != fullW * fullH)
            {
                _frameW = fullW;
                _frameH = fullH;
                _frameArgb = new UInt32[fullW * fullH];
            }

            if (fmt == PixelFormatRgb565)
            {
                fixed (Byte* srcBase = raw)
                fixed (UInt32* dstBase = _frameArgb)
                {
                    UInt16* s16 = (UInt16*)srcBase;
                    for (Int32 y = dy; y < dy + dh; y++)
                    {
                        UInt32* dRow = dstBase + (y * fullW) + dx;
                        for (Int32 x = 0; x < dw; x++)
                        {
                            UInt32 c = *s16++;
                            UInt32 r5 = (c >> 11) & 0x1FU;
                            UInt32 g6 = (c >> 5) & 0x3FU;
                            UInt32 b5 = c & 0x1FU;
                            UInt32 r = (r5 << 3) | (r5 >> 2);
                            UInt32 g = (g6 << 2) | (g6 >> 4);
                            UInt32 b = (b5 << 3) | (b5 >> 2);
                            dRow[x] = 0xFF000000U | (r << 16) | (g << 8) | b;
                        }
                    }
                }
            }
            else
            {
                Int32 src = 0;
                Int32 rowBytes = dw * 4;
                for (Int32 y = dy; y < dy + dh; y++)
                {
                    Span<Byte> dstRow = MemoryMarshal.AsBytes(_frameArgb.AsSpan((y * fullW) + dx, dw));
                    raw.AsSpan(src, rowBytes).CopyTo(dstRow);
                    src += rowBytes;
                }
            }
        }

        return true;
    }

    private static Boolean ReadExact(Stream s, Byte[] buf, Int32 offset, Int32 count)
    {
        Int32 got = 0;
        while (got < count)
        {
            Int32 chunk = Math.Min(65536, count - got);
            Int32 n = s.Read(buf, offset + got, chunk);
            if (n <= 0) return false;
            got += n;
        }

        return true;
    }

    private void DisconnectActive()
    {
        lock (_sendLock)
        {
            DisconnectActiveLocked();
        }
    }

    private void DisconnectActiveLocked()
    {
        _connected = false;
        _connectedHost = String.Empty;
        try { _stream?.Dispose(); } catch { }
        try { _client?.Close(); } catch { }
        _stream = null;
        _client = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sendReady.Set();
        DisconnectActive();
    }
}
