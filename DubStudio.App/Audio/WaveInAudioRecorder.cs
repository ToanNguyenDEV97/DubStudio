using System.IO;
using System.Runtime.InteropServices;

namespace DubStudio.App.Audio;

/// <summary>
/// Bộ thu âm Microphone PCM 44.1 kHz 16-bit Mono thuần Win32 (winmm.dll) dùng vòng đệm ghim an toàn (CALLBACK_NULL),
/// không phụ thuộc bất kỳ thư viện ngoài nào và hoạt động ổn định trên mọi máy Windows 10/11.
/// </summary>
public sealed class WaveInAudioRecorder : IDisposable
{
    private const int SampleRate = 44100;
    private const short Channels = 1;
    private const short BitsPerSample = 16;
    private const int BufferBytes = 8820; // ~100 ms mỗi buffer
    private const int BufferCount = 4;
    private const uint WHDR_DONE = 0x00000001;
    private const uint WAVE_MAPPER = unchecked((uint)-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    private static extern int waveInGetNumDevs();

    [DllImport("winmm.dll")]
    private static extern int waveInOpen(
        out IntPtr phwi,
        uint uDeviceID,
        ref WAVEFORMATEX pwfx,
        IntPtr dwCallback,
        IntPtr dwInstance,
        uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern int waveInPrepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveInAddBuffer(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveInStart(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInStop(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInReset(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInClose(IntPtr hwi);

    private readonly object _gate = new();
    private IntPtr _hWaveIn = IntPtr.Zero;
    private readonly byte[][] _buffers = new byte[BufferCount][];
    private readonly GCHandle[] _dataPins = new GCHandle[BufferCount];
    private readonly IntPtr[] _hdrPtrs = new IntPtr[BufferCount];
    private MemoryStream? _pcmStream;
    private CancellationTokenSource? _pollCts;
    private Task? _pollTask;
    private bool _isRecording;
    private bool _disposed;

    public event Action<double, double>? LevelAndDurationUpdated; // (PeakLevel 0..1, RecordedSeconds)

    public static bool HasMicrophoneDevice()
    {
        try { return waveInGetNumDevs() > 0; }
        catch { return false; }
    }

    public bool IsRecording => _isRecording;

    public double RecordedSeconds
    {
        get
        {
            lock (_gate)
            {
                return _pcmStream == null ? 0.0 : _pcmStream.Length / (double)(SampleRate * 2);
            }
        }
    }

    public void StartRecording()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(WaveInAudioRecorder));
        if (_isRecording) return;

        if (!HasMicrophoneDevice())
            throw new InvalidOperationException("Không tìm thấy thiết bị Microphone nào trên máy tính. Hãy cắm Mic / Tai nghe và kiểm tra quyền Microphone trong Windows.");

        var fmt = new WAVEFORMATEX
        {
            wFormatTag = 1, // WAVE_FORMAT_PCM
            nChannels = (ushort)Channels,
            nSamplesPerSec = SampleRate,
            wBitsPerSample = (ushort)BitsPerSample,
            nBlockAlign = (ushort)(Channels * (BitsPerSample / 8)),
            nAvgBytesPerSec = (uint)(SampleRate * Channels * (BitsPerSample / 8)),
            cbSize = 0
        };

        int mmRes = waveInOpen(out _hWaveIn, WAVE_MAPPER, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
        if (mmRes != 0 || _hWaveIn == IntPtr.Zero)
            throw new InvalidOperationException($"Không thể mở thiết bị Microphone (mã lỗi WinMM: {mmRes}). Hãy kiểm tra quyền truy cập Microphone của ứng dụng trong Windows Settings.");

        _pcmStream = new MemoryStream(SampleRate * 2 * 30);
        uint hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();

        for (int i = 0; i < BufferCount; i++)
        {
            _buffers[i] = new byte[BufferBytes];
            _dataPins[i] = GCHandle.Alloc(_buffers[i], GCHandleType.Pinned);

            var hdr = new WAVEHDR
            {
                lpData = _dataPins[i].AddrOfPinnedObject(),
                dwBufferLength = BufferBytes,
                dwBytesRecorded = 0,
                dwFlags = 0
            };

            _hdrPtrs[i] = Marshal.AllocHGlobal((int)hdrSize);
            Marshal.StructureToPtr(hdr, _hdrPtrs[i], false);
            waveInPrepareHeader(_hWaveIn, _hdrPtrs[i], hdrSize);
            waveInAddBuffer(_hWaveIn, _hdrPtrs[i], hdrSize);
        }

        int startRes = waveInStart(_hWaveIn);
        if (startRes != 0)
        {
            CleanupNativeBuffers();
            throw new InvalidOperationException($"Không thể bắt đầu thu âm (mã lỗi WinMM: {startRes}).");
        }

        _isRecording = true;
        _pollCts = new CancellationTokenSource();
        var token = _pollCts.Token;
        _pollTask = Task.Run(() => PollBuffersLoop(token), CancellationToken.None);
    }

    private void PollBuffersLoop(CancellationToken ct)
    {
        uint hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();
        while (!ct.IsCancellationRequested)
        {
            bool anyDrained = false;
            for (int i = 0; i < BufferCount; i++)
            {
                if (_hdrPtrs[i] == IntPtr.Zero) continue;
                var hdr = Marshal.PtrToStructure<WAVEHDR>(_hdrPtrs[i]);
                if ((hdr.dwFlags & WHDR_DONE) == 0)
                    continue;

                anyDrained = true;
                int recorded = (int)Math.Min(hdr.dwBytesRecorded, BufferBytes);
                double peak = 0.0;

                if (recorded >= 2)
                {
                    var buf = _buffers[i];
                    int maxAbs = 0;
                    for (int b = 0; b + 1 < recorded; b += 2)
                    {
                        short s = (short)(buf[b] | (buf[b + 1] << 8));
                        int abs = s == short.MinValue ? 32767 : Math.Abs(s);
                        if (abs > maxAbs) maxAbs = abs;
                    }
                    peak = Math.Clamp(maxAbs / 26000.0, 0.0, 1.0);

                    double totalSec;
                    lock (_gate)
                    {
                        _pcmStream?.Write(buf, 0, recorded);
                        totalSec = _pcmStream == null ? 0.0 : _pcmStream.Length / (double)(SampleRate * 2);
                    }
                    LevelAndDurationUpdated?.Invoke(peak, totalSec);
                }

                if (!ct.IsCancellationRequested && _hWaveIn != IntPtr.Zero)
                {
                    hdr.dwBytesRecorded = 0;
                    hdr.dwFlags &= ~WHDR_DONE;
                    Marshal.StructureToPtr(hdr, _hdrPtrs[i], false);
                    waveInAddBuffer(_hWaveIn, _hdrPtrs[i], hdrSize);
                }
            }

            if (!anyDrained)
                Thread.Sleep(15);
        }
    }

    public double StopAndSaveWav(string outputWavPath, bool autoNormalizeGain = true)
    {
        if (!_isRecording)
            return 0.0;

        _isRecording = false;
        _pollCts?.Cancel();
        try { _pollTask?.Wait(800); } catch { }

        if (_hWaveIn != IntPtr.Zero)
        {
            try { waveInStop(_hWaveIn); } catch { }
            try { waveInReset(_hWaveIn); } catch { }

            // Rút nốt dữ liệu còn nằm trong buffer cuối cùng sau khi Reset
            for (int i = 0; i < BufferCount; i++)
            {
                if (_hdrPtrs[i] == IntPtr.Zero) continue;
                var hdr = Marshal.PtrToStructure<WAVEHDR>(_hdrPtrs[i]);
                int recorded = (int)Math.Min(hdr.dwBytesRecorded, BufferBytes);
                if (recorded >= 2)
                {
                    lock (_gate)
                    {
                        _pcmStream?.Write(_buffers[i], 0, recorded - (recorded % 2));
                    }
                }
            }
        }

        byte[] rawPcm;
        lock (_gate)
        {
            rawPcm = _pcmStream?.ToArray() ?? Array.Empty<byte>();
            _pcmStream?.Dispose();
            _pcmStream = null;
        }

        CleanupNativeBuffers();

        if (rawPcm.Length < 4410) // < 0.05s
            return 0.0;

        if (autoNormalizeGain)
            NormalizePcm16InPlace(rawPcm);

        var dir = Path.GetDirectoryName(outputWavPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        using (var fs = new FileStream(outputWavPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write("RIFF"u8);
            bw.Write(36 + rawPcm.Length);
            bw.Write("WAVE"u8);
            bw.Write("fmt "u8);
            bw.Write(16);
            bw.Write((short)1); // PCM
            bw.Write((short)Channels);
            bw.Write(SampleRate);
            bw.Write(SampleRate * Channels * 2);
            bw.Write((short)(Channels * 2));
            bw.Write(BitsPerSample);
            bw.Write("data"u8);
            bw.Write(rawPcm.Length);
            bw.Write(rawPcm);
        }

        return Math.Round(rawPcm.Length / (double)(SampleRate * 2), 3);
    }

    private static void NormalizePcm16InPlace(byte[] pcm)
    {
        int maxPeak = 0;
        for (int i = 0; i + 1 < pcm.Length; i += 2)
        {
            short s = (short)(pcm[i] | (pcm[i + 1] << 8));
            int abs = s == short.MinValue ? 32767 : Math.Abs(s);
            if (abs > maxPeak) maxPeak = abs;
        }

        // Chỉ khuếch đại nhẹ (tối đa 3.2x) nếu mic thu nhỏ nhưng vẫn có tiếng thoại thật (> 550)
        if (maxPeak < 550 || maxPeak >= 27000)
            return;

        double gain = Math.Min(3.2, 26500.0 / maxPeak);
        for (int i = 0; i + 1 < pcm.Length; i += 2)
        {
            short s = (short)(pcm[i] | (pcm[i + 1] << 8));
            int boosted = Math.Clamp((int)Math.Round(s * gain), short.MinValue + 2, short.MaxValue - 2);
            pcm[i] = (byte)(boosted & 0xFF);
            pcm[i + 1] = (byte)((boosted >> 8) & 0xFF);
        }
    }

    private void CleanupNativeBuffers()
    {
        uint hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();
        for (int i = 0; i < BufferCount; i++)
        {
            if (_hdrPtrs[i] != IntPtr.Zero)
            {
                if (_hWaveIn != IntPtr.Zero)
                {
                    try { waveInUnprepareHeader(_hWaveIn, _hdrPtrs[i], hdrSize); } catch { }
                }
                Marshal.FreeHGlobal(_hdrPtrs[i]);
                _hdrPtrs[i] = IntPtr.Zero;
            }
            if (_dataPins[i].IsAllocated)
                _dataPins[i].Free();
        }

        if (_hWaveIn != IntPtr.Zero)
        {
            try { waveInClose(_hWaveIn); } catch { }
            _hWaveIn = IntPtr.Zero;
        }

        _pollCts?.Dispose();
        _pollCts = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isRecording = false;
        _pollCts?.Cancel();
        try { _pollTask?.Wait(400); } catch { }
        if (_hWaveIn != IntPtr.Zero)
        {
            try { waveInStop(_hWaveIn); } catch { }
            try { waveInReset(_hWaveIn); } catch { }
        }
        CleanupNativeBuffers();
        lock (_gate)
        {
            _pcmStream?.Dispose();
            _pcmStream = null;
        }
    }
}
