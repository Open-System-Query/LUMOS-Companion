using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LUMOS.Companion;

/// <summary>
/// Zero-dependency real-time stereo 48 kHz 16-bit PCM audio player for LUMOS Companion.
/// Uses native Windows Multimedia (winmm.dll) waveOut ring buffers on Windows and
/// paplay/aplay piping on Linux.
/// </summary>
public sealed class CompanionAudioPlayer : IDisposable
{
    private const Int32 SampleRate = 48000;
    private const Int32 Channels = 2;
    private const Int32 BitsPerSample = 16;
    private const Int32 BlockAlign = Channels * (BitsPerSample / 8);
    private const Int32 SlotCount = 12;

    private readonly Object _sync = new();
    private Boolean _disposed;

    // Windows waveOut state
    private IntPtr _hWaveOut;
    private WaveSlot[]? _slots;

    // Linux pipe fallback state
    private Process? _linuxProc;
    private Stream? _linuxStream;
    private Int64 _lastLinuxSpawnAttemptMs;

    private sealed class WaveSlot
    {
        public Byte[] Buffer = [];
        public GCHandle BufferPin;
        public IntPtr HdrPtr;
        public Boolean Prepared;
        public Boolean InUse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public UInt16 wFormatTag;
        public UInt16 nChannels;
        public UInt32 nSamplesPerSec;
        public UInt32 nAvgBytesPerSec;
        public UInt16 nBlockAlign;
        public UInt16 wBitsPerSample;
        public UInt16 cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr lpData;
        public UInt32 dwBufferLength;
        public UInt32 dwBytesRecorded;
        public IntPtr dwUser;
        public UInt32 dwFlags;
        public UInt32 dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    private const UInt16 WaveFormatPcm = 1;
    private const UInt32 WaveMapper = 0xFFFFFFFFU;
    private const UInt32 WhdrDone = 0x00000001U;

    [DllImport("winmm.dll")]
    private static extern UInt32 waveOutOpen(
        out IntPtr phwo,
        UInt32 uDeviceID,
        ref WaveFormatEx pwfx,
        IntPtr dwCallback,
        IntPtr dwInstance,
        UInt32 fdwOpen);

    [DllImport("winmm.dll")]
    private static extern UInt32 waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, UInt32 cbwh);

    [DllImport("winmm.dll")]
    private static extern UInt32 waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, UInt32 cbwh);

    [DllImport("winmm.dll")]
    private static extern UInt32 waveOutWrite(IntPtr hwo, IntPtr pwh, UInt32 cbwh);

    [DllImport("winmm.dll")]
    private static extern UInt32 waveOutReset(IntPtr hwo);

    [DllImport("winmm.dll")]
    private static extern UInt32 waveOutClose(IntPtr hwo);

    public void EnqueuePcm(Byte[] pcm)
    {
        if (_disposed || pcm is null || pcm.Length < BlockAlign)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed) return;

            if (OperatingSystem.IsWindows())
            {
                EnqueueWindowsLocked(pcm);
            }
            else if (OperatingSystem.IsLinux())
            {
                EnqueueLinuxLocked(pcm);
            }
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            CloseWindowsLocked();
            CloseLinuxLocked();
        }
    }

    private void EnsureWindowsOpenLocked()
    {
        if (_hWaveOut != IntPtr.Zero) return;

        WaveFormatEx fmt = new()
        {
            wFormatTag = WaveFormatPcm,
            nChannels = Channels,
            nSamplesPerSec = SampleRate,
            nBlockAlign = BlockAlign,
            nAvgBytesPerSec = SampleRate * BlockAlign,
            wBitsPerSample = BitsPerSample,
            cbSize = 0
        };

        UInt32 rc = waveOutOpen(out IntPtr hwo, WaveMapper, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
        if (rc != 0 || hwo == IntPtr.Zero)
        {
            return;
        }

        _hWaveOut = hwo;
        Int32 hdrSize = Marshal.SizeOf<WaveHdr>();
        _slots = new WaveSlot[SlotCount];
        for (Int32 i = 0; i < SlotCount; i++)
        {
            Byte[] buf = new Byte[8192];
            GCHandle pin = GCHandle.Alloc(buf, GCHandleType.Pinned);
            IntPtr hdrPtr = Marshal.AllocHGlobal(hdrSize);
            Marshal.StructureToPtr(new WaveHdr(), hdrPtr, false);
            _slots[i] = new WaveSlot
            {
                Buffer = buf,
                BufferPin = pin,
                HdrPtr = hdrPtr
            };
        }
    }

    private void EnqueueWindowsLocked(Byte[] pcm)
    {
        EnsureWindowsOpenLocked();
        if (_hWaveOut == IntPtr.Zero || _slots is null) return;

        UInt32 hdrSize = (UInt32)Marshal.SizeOf<WaveHdr>();
        WaveSlot? target = null;

        for (Int32 i = 0; i < _slots.Length; i++)
        {
            WaveSlot s = _slots[i];
            if (!s.InUse)
            {
                target = s;
                break;
            }

            WaveHdr h = Marshal.PtrToStructure<WaveHdr>(s.HdrPtr);
            if ((h.dwFlags & WhdrDone) != 0)
            {
                if (s.Prepared)
                {
                    _ = waveOutUnprepareHeader(_hWaveOut, s.HdrPtr, hdrSize);
                    s.Prepared = false;
                }

                s.InUse = false;
                target = s;
                break;
            }
        }

        // All buffers full: drop packet to cap latency cleanly rather than accumulating multi-second lag
        if (target is null)
        {
            return;
        }

        if (target.Buffer.Length < pcm.Length)
        {
            if (target.BufferPin.IsAllocated) target.BufferPin.Free();
            target.Buffer = new Byte[pcm.Length];
            target.BufferPin = GCHandle.Alloc(target.Buffer, GCHandleType.Pinned);
        }

        Buffer.BlockCopy(pcm, 0, target.Buffer, 0, pcm.Length);
        WaveHdr newHdr = new()
        {
            lpData = target.BufferPin.AddrOfPinnedObject(),
            dwBufferLength = (UInt32)pcm.Length,
            dwBytesRecorded = 0,
            dwUser = IntPtr.Zero,
            dwFlags = 0,
            dwLoops = 0,
            lpNext = IntPtr.Zero,
            reserved = IntPtr.Zero
        };
        Marshal.StructureToPtr(newHdr, target.HdrPtr, false);

        if (waveOutPrepareHeader(_hWaveOut, target.HdrPtr, hdrSize) != 0)
        {
            return;
        }

        target.Prepared = true;
        if (waveOutWrite(_hWaveOut, target.HdrPtr, hdrSize) == 0)
        {
            target.InUse = true;
        }
        else
        {
            _ = waveOutUnprepareHeader(_hWaveOut, target.HdrPtr, hdrSize);
            target.Prepared = false;
        }
    }

    private void CloseWindowsLocked()
    {
        if (_hWaveOut != IntPtr.Zero)
        {
            try { _ = waveOutReset(_hWaveOut); } catch { }
            UInt32 hdrSize = (UInt32)Marshal.SizeOf<WaveHdr>();
            if (_slots is not null)
            {
                for (Int32 i = 0; i < _slots.Length; i++)
                {
                    WaveSlot s = _slots[i];
                    if (s.Prepared)
                    {
                        try { _ = waveOutUnprepareHeader(_hWaveOut, s.HdrPtr, hdrSize); } catch { }
                    }

                    if (s.HdrPtr != IntPtr.Zero) Marshal.FreeHGlobal(s.HdrPtr);
                    if (s.BufferPin.IsAllocated) s.BufferPin.Free();
                }

                _slots = null;
            }

            try { _ = waveOutClose(_hWaveOut); } catch { }
            _hWaveOut = IntPtr.Zero;
        }
    }

    private void EnqueueLinuxLocked(Byte[] pcm)
    {
        if (_linuxStream is null)
        {
            Int64 nowMs = Environment.TickCount64;
            if (nowMs - _lastLinuxSpawnAttemptMs < 1500) return;
            _lastLinuxSpawnAttemptMs = nowMs;

            String[] cmds =
            [
                "paplay --raw --rate=48000 --channels=2 --format=s16le",
                "aplay -q -f S16_LE -r 48000 -c 2 -t raw"
            ];
            for (Int32 i = 0; i < cmds.Length; i++)
            {
                String[] parts = cmds[i].Split(' ', 2);
                try
                {
                    ProcessStartInfo psi = new()
                    {
                        FileName = parts[0],
                        Arguments = parts.Length > 1 ? parts[1] : String.Empty,
                        UseShellExecute = false,
                        RedirectStandardInput = true,
                        CreateNoWindow = true
                    };
                    Process? p = Process.Start(psi);
                    if (p is not null && !p.HasExited)
                    {
                        _linuxProc = p;
                        _linuxStream = p.StandardInput.BaseStream;
                        break;
                    }
                }
                catch { }
            }
        }

        if (_linuxStream is not null)
        {
            try
            {
                _linuxStream.Write(pcm, 0, pcm.Length);
            }
            catch
            {
                CloseLinuxLocked();
            }
        }
    }

    private void CloseLinuxLocked()
    {
        try { _linuxStream?.Dispose(); } catch { }
        try { if (_linuxProc is not null && !_linuxProc.HasExited) _linuxProc.Kill(); } catch { }
        try { _linuxProc?.Dispose(); } catch { }
        _linuxStream = null;
        _linuxProc = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Reset();
    }
}
