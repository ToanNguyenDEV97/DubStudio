using System.Diagnostics;
using System.IO;
using System.Text;
using DubStudio.Engines.Media;
using Vortice.Multimedia;
using Vortice.XAudio2;

namespace DubStudio.App.Audio;

/// <summary>
/// Bộ phát âm thanh độ trễ siêu thấp dựa trực tiếp trên DirectX XAudio2 (Vortice.XAudio2).
/// Hoạt động trên mọi bản Windows 10/11 (không phụ thuộc C:\Windows\System32\wmp.dll),
/// không tranh chấp luồng giải mã video của Flyleaf, hỗ trợ âm lượng 0–150%+ và tốc độ 0.25x–4.0x.
/// </summary>
public sealed class FlyleafAudioPlayer : IDisposable
{
    private readonly object _syncLock = new();
    private IXAudio2? _xaudio;
    private IXAudio2MasteringVoice? _masterVoice;
    private IXAudio2SourceVoice? _sourceVoice;
    private AudioBuffer? _activeBuffer;

    private float _volume = 1.0f;
    private float _speedRatio = 1.0f;
    private int _sampleRate = 44100;
    private int _totalFrames;
    private int _baseFrameOffset;
    private ulong _baseSamplesPlayed;
    private volatile bool _userFlushing;
    private volatile bool _ended;
    private bool _disposed;

    public event EventHandler? PlaybackEnded;
    public event EventHandler<string>? MediaFailed;

    public double Volume
    {
        get => _volume;
        set
        {
            float clamped = (float)Math.Clamp(value, 0.0, 2.0);
            _volume = clamped;
            lock (_syncLock)
            {
                if (!_disposed && _sourceVoice != null)
                {
                    try { _sourceVoice.SetVolume(clamped); } catch { }
                }
            }
        }
    }

    public double SpeedRatio
    {
        get => _speedRatio;
        set
        {
            float clamped = (float)Math.Clamp(value, 0.25, 4.0);
            _speedRatio = clamped;
            lock (_syncLock)
            {
                if (!_disposed && _sourceVoice != null)
                {
                    try { _sourceVoice.SetFrequencyRatio(clamped, 0); } catch { }
                }
            }
        }
    }

    public bool IsPlaying
    {
        get
        {
            lock (_syncLock)
            {
                if (_disposed || _ended || _sourceVoice == null) return false;
                try { return _sourceVoice.State.BuffersQueued > 0; }
                catch { return false; }
            }
        }
    }

    public bool HasDuration => !_disposed && _totalFrames > 0 && _sampleRate > 0;

    public double DurationSeconds =>
        HasDuration ? _totalFrames / (double)_sampleRate : 0.0;

    public double PositionSeconds
    {
        get
        {
            lock (_syncLock)
            {
                if (_disposed || _sourceVoice == null || _sampleRate <= 0) return 0.0;
                try
                {
                    ulong played = _sourceVoice.State.SamplesPlayed;
                    ulong delta = played >= _baseSamplesPlayed ? played - _baseSamplesPlayed : 0UL;
                    double pos = (_baseFrameOffset + (double)delta) / _sampleRate;
                    return Math.Clamp(pos, 0.0, DurationSeconds);
                }
                catch
                {
                    return 0.0;
                }
            }
        }
    }

    public void PlayFile(string filePath, double volume = 1.0, double speed = 1.0, double startOffsetSec = 0.0)
    {
        if (_disposed || string.IsNullOrWhiteSpace(filePath)) return;

        var fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            MediaFailed?.Invoke(this, $"Không tìm thấy tệp âm thanh: {fullPath}");
            return;
        }

        _volume = (float)Math.Clamp(volume, 0.0, 2.0);
        _speedRatio = (float)Math.Clamp(speed, 0.25, 4.0);

        if (!TryLoadPcmPayload(fullPath, out var waveFormat, out var pcmBytes, out int blockAlign, out var loadErr))
        {
            MediaFailed?.Invoke(this, loadErr ?? "Không giải mã được tệp âm thanh.");
            return;
        }

        lock (_syncLock)
        {
            if (_disposed) return;
            try
            {
                EnsureEngineInitialized();
                CleanupActiveVoiceUnsafe();

                int totalFrames = pcmBytes.Length / Math.Max(1, blockAlign);
                if (totalFrames <= 0) return;

                int startFrame = startOffsetSec > 0.03
                    ? Math.Clamp((int)Math.Round(startOffsetSec * waveFormat.SampleRate), 0, Math.Max(0, totalFrames - 1))
                    : 0;

                var voice = _xaudio!.CreateSourceVoice(waveFormat, VoiceFlags.None, maxFrequencyRatio: 4.0f);
                voice.SetVolume(_volume);
                voice.SetFrequencyRatio(_speedRatio, 0);
                voice.BufferEnd += OnVoiceBufferEnd;

                var buffer = new AudioBuffer(pcmBytes, BufferFlags.EndOfStream);
                if (startFrame > 0 && startFrame < totalFrames)
                {
                    buffer.PlayBegin = (uint)startFrame;
                    buffer.PlayLength = (uint)(totalFrames - startFrame);
                }

                _sampleRate = waveFormat.SampleRate;
                _totalFrames = totalFrames;
                _baseFrameOffset = startFrame;
                _baseSamplesPlayed = 0;
                _ended = false;
                _userFlushing = false;

                _activeBuffer = buffer;
                _sourceVoice = voice;

                voice.SubmitSourceBuffer(buffer);
                voice.Start();
            }
            catch (Exception ex)
            {
                CleanupActiveVoiceUnsafe();
                MediaFailed?.Invoke(this, ex.Message);
            }
        }
    }

    public void SeekSeconds(double seconds)
    {
        lock (_syncLock)
        {
            if (_disposed || _sourceVoice == null || _activeBuffer == null || _totalFrames <= 0 || _sampleRate <= 0)
                return;

            try
            {
                int targetFrame = Math.Clamp((int)Math.Round(Math.Max(0, seconds) * _sampleRate), 0, Math.Max(0, _totalFrames - 1));
                _userFlushing = true;
                _sourceVoice.Stop();
                _sourceVoice.FlushSourceBuffers();

                _activeBuffer.PlayBegin = (uint)targetFrame;
                _activeBuffer.PlayLength = (uint)(_totalFrames - targetFrame);
                _baseFrameOffset = targetFrame;
                _baseSamplesPlayed = _sourceVoice.State.SamplesPlayed;
                _ended = false;
                _userFlushing = false;

                _sourceVoice.SubmitSourceBuffer(_activeBuffer);
                _sourceVoice.Start();
            }
            catch
            {
                _userFlushing = false;
            }
        }
    }

    public void Stop()
    {
        lock (_syncLock)
        {
            if (_disposed) return;
            CleanupActiveVoiceUnsafe();
        }
    }

    private void OnVoiceBufferEnd(IntPtr context)
    {
        if (_disposed || _userFlushing) return;
        _ended = true;
        PlaybackEnded?.Invoke(this, EventArgs.Empty);
    }

    private void EnsureEngineInitialized()
    {
        if (_xaudio != null && _masterVoice != null) return;
        _xaudio ??= XAudio2.XAudio2Create();
        _masterVoice ??= _xaudio.CreateMasteringVoice();
    }

    private void CleanupActiveVoiceUnsafe()
    {
        _userFlushing = true;
        if (_sourceVoice != null)
        {
            try
            {
                _sourceVoice.BufferEnd -= OnVoiceBufferEnd;
                _sourceVoice.Stop();
                _sourceVoice.FlushSourceBuffers();
                _sourceVoice.DestroyVoice();
                _sourceVoice.Dispose();
            }
            catch { }
            _sourceVoice = null;
        }

        if (_activeBuffer != null)
        {
            try { _activeBuffer.Dispose(); } catch { }
            _activeBuffer = null;
        }

        _totalFrames = 0;
        _baseFrameOffset = 0;
        _baseSamplesPlayed = 0;
        _ended = false;
        _userFlushing = false;
    }

    private static bool TryLoadPcmPayload(
        string filePath,
        out WaveFormat format,
        out byte[] pcmBytes,
        out int blockAlign,
        out string? error)
    {
        format = null!;
        pcmBytes = Array.Empty<byte>();
        blockAlign = 4;
        error = null;

        if (TryReadWavFile(filePath, out format, out pcmBytes, out blockAlign))
            return true;

        // Dự phòng cho file .mp3 / .flac / .m4a (ví dụ từ Local TTS test): giải mã nhanh sang PCM 44.1kHz Stereo bằng FFmpeg
        try
        {
            var ffmpegExe = FfmpegService.ResolveExecutablePath("ffmpeg", "ffmpeg");
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(filePath);
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("s16le");
            psi.ArgumentList.Add("-acodec");
            psi.ArgumentList.Add("pcm_s16le");
            psi.ArgumentList.Add("-ar");
            psi.ArgumentList.Add("44100");
            psi.ArgumentList.Add("-ac");
            psi.ArgumentList.Add("2");
            psi.ArgumentList.Add("pipe:1");

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                error = "Không khởi chạy được FFmpeg để giải mã âm thanh.";
                return false;
            }

            using var ms = new MemoryStream();
            proc.StandardOutput.BaseStream.CopyTo(ms);
            var errText = proc.StandardError.ReadToEnd();
            proc.WaitForExit();

            if (proc.ExitCode != 0 || ms.Length < 4)
            {
                error = string.IsNullOrWhiteSpace(errText) ? "Tệp âm thanh rỗng." : errText.Trim();
                return false;
            }

            pcmBytes = ms.ToArray();
            blockAlign = 4;
            format = new WaveFormat(44100, 16, 2);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryReadWavFile(
        string wavPath,
        out WaveFormat format,
        out byte[] pcmBytes,
        out int blockAlign)
    {
        format = null!;
        pcmBytes = Array.Empty<byte>();
        blockAlign = 0;

        try
        {
            using var fs = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 44) return false;

            using var br = new BinaryReader(fs);
            if (Encoding.ASCII.GetString(br.ReadBytes(4)) != "RIFF") return false;
            _ = br.ReadInt32();
            if (Encoding.ASCII.GetString(br.ReadBytes(4)) != "WAVE") return false;

            short audioTag = 0;
            short channels = 0;
            int sampleRate = 0;
            short bitsPerSample = 0;

            while (fs.Position + 8 <= fs.Length)
            {
                var chunkId = Encoding.ASCII.GetString(br.ReadBytes(4));
                int chunkSize = br.ReadInt32();
                if (chunkSize < 0) return false;

                if (chunkId == "fmt ")
                {
                    if (chunkSize < 16 || fs.Position + chunkSize > fs.Length) return false;
                    long nextPos = fs.Position + chunkSize + (chunkSize & 1);
                    audioTag = br.ReadInt16();
                    channels = br.ReadInt16();
                    sampleRate = br.ReadInt32();
                    _ = br.ReadInt32();
                    blockAlign = br.ReadInt16();
                    bitsPerSample = br.ReadInt16();
                    fs.Position = Math.Min(nextPos, fs.Length);
                }
                else if (chunkId == "data")
                {
                    if (channels <= 0 || sampleRate <= 0) return false;

                    if (audioTag == 1 && bitsPerSample is 8 or 16 or 24 or 32)
                    {
                        blockAlign = channels * (bitsPerSample / 8);
                        format = new WaveFormat(sampleRate, bitsPerSample, channels);
                    }
                    else if (audioTag == 3 && bitsPerSample == 32)
                    {
                        blockAlign = channels * 4;
                        format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
                    }
                    else
                    {
                        return false;
                    }

                    int avail = (int)Math.Min((long)chunkSize, fs.Length - fs.Position);
                    avail = (avail / blockAlign) * blockAlign;
                    if (avail <= 0) return false;

                    pcmBytes = br.ReadBytes(avail);
                    return pcmBytes.Length >= blockAlign;
                }
                else
                {
                    long skip = (long)chunkSize + (chunkSize & 1);
                    if (fs.Position + skip > fs.Length) break;
                    fs.Position += skip;
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        lock (_syncLock)
        {
            if (_disposed) return;
            _disposed = true;
            CleanupActiveVoiceUnsafe();

            try { _masterVoice?.DestroyVoice(); _masterVoice?.Dispose(); } catch { }
            _masterVoice = null;

            try { _xaudio?.Dispose(); } catch { }
            _xaudio = null;
        }
    }
}
