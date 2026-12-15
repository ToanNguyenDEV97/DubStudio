using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DubStudio.Core.Models;

namespace DubStudio.Engines.Media;

public record VideoMediaInfo(double Duration, int Width, int Height, double Fps);

public record PixelBox(int X, int Y, int Width, int Height);

public class FfmpegService
{
    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;

    public FfmpegService(string ffmpegPath = "ffmpeg", string ffprobePath = "ffprobe")
    {
        _ffmpegPath = ResolveExecutablePath(ffmpegPath, "ffmpeg");
        _ffprobePath = ResolveExecutablePath(ffprobePath, "ffprobe");
    }

    public static string ResolveExecutablePath(string? configuredPath, string toolName = "ffmpeg")
    {
        var exeName = $"{toolName}.exe";

        // 1. Ưu tiên đường dẫn người dùng tự trỏ (nếu file thực sự tồn tại)
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath.Trim()))
            return configuredPath.Trim();

        // 2. Tự động tìm bộ FFmpeg đóng gói kèm app (tools\ffmpeg\ hoặc FFmpeg\) hoặc trong AppData
        var searchPaths = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg", exeName),
            Path.Combine(AppContext.BaseDirectory, "FFmpeg", exeName),
            Path.Combine(AppContext.BaseDirectory, "ffmpeg", exeName),
            Path.Combine(AppContext.BaseDirectory, exeName),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DubStudio", "ffmpeg", "bin", exeName)
        };

        foreach (var candidate in searchPaths)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        // 3. Cuối cùng mới tìm theo PATH hệ thống
        return string.IsNullOrWhiteSpace(configuredPath) ? toolName : configuredPath.Trim();
    }

    private static string Inv(double val, string fmt = "0.000") =>
        val.ToString(fmt, CultureInfo.InvariantCulture);

    private async Task<string> RunProcessAsync(string exe, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Win32Exception)
        {
            throw new InvalidOperationException(
                $"Không tìm thấy '{exe}'. Hãy cài FFmpeg hoặc cấu hình đường dẫn đầy đủ trong Cài đặt AI.");
        }

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        await proc.WaitForExitAsync(ct);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Lỗi chạy {exe} (code {proc.ExitCode}):\n{stderr}");

        return stdout;
    }

    public async Task<double> GetMediaDurationAsync(string mediaPath, CancellationToken ct = default)
    {
        var outJson = await RunProcessAsync(_ffprobePath, new[]
        {
            "-v", "error",
            "-show_entries", "format=duration",
            "-of", "json",
            mediaPath
        }, ct);

        using var doc = JsonDocument.Parse(outJson);
        if (doc.RootElement.TryGetProperty("format", out var fmt) &&
            fmt.TryGetProperty("duration", out var durProp) &&
            double.TryParse(durProp.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var dur))
        {
            return dur;
        }
        return 0.0;
    }

    public async Task<VideoMediaInfo> GetVideoMediaInfoAsync(string videoPath, CancellationToken ct = default)
    {
        var outJson = await RunProcessAsync(_ffprobePath, new[]
        {
            "-v", "error",
            "-select_streams", "v:0",
            "-show_entries", "stream=width,height,r_frame_rate",
            "-show_entries", "format=duration",
            "-of", "json",
            videoPath
        }, ct);

        using var doc = JsonDocument.Parse(outJson);
        double duration = 0;
        int width = 0, height = 0;
        double fps = 25;

        if (doc.RootElement.TryGetProperty("format", out var fmt) &&
            fmt.TryGetProperty("duration", out var dProp))
        {
            double.TryParse(dProp.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out duration);
        }

        if (doc.RootElement.TryGetProperty("streams", out var streams) && streams.GetArrayLength() > 0)
        {
            var st = streams[0];
            if (st.TryGetProperty("width", out var wProp)) width = wProp.GetInt32();
            if (st.TryGetProperty("height", out var hProp)) height = hProp.GetInt32();
            if (st.TryGetProperty("r_frame_rate", out var fpsProp))
            {
                var raw = fpsProp.GetString() ?? "";
                var parts = raw.Split('/');
                if (parts.Length == 2 &&
                    double.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var num) &&
                    double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var den) &&
                    den > 0)
                {
                    fps = Math.Round(num / den, 2);
                }
                else if (double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var direct))
                {
                    fps = Math.Round(direct, 2);
                }
            }
        }

        return new VideoMediaInfo(duration, width, height, fps);
    }

    public async Task<bool> HasAudioStreamAsync(string videoPath, CancellationToken ct = default)
    {
        var output = await RunProcessAsync(_ffprobePath, new[]
        {
            "-v", "error",
            "-select_streams", "a",
            "-show_entries", "stream=codec_type",
            "-of", "csv=p=0",
            videoPath
        }, ct);

        return !string.IsNullOrWhiteSpace(output);
    }

    public async Task ExtractAudioForAsrAsync(string videoPath, string outWav, CancellationToken ct = default)
    {
        await RunProcessAsync(_ffmpegPath, new[]
        {
            "-y", "-i", videoPath,
            "-vn", "-acodec", "pcm_s16le", "-ar", "16000", "-ac", "1",
            outWav
        }, ct);
    }

    public async Task<List<string>> ExtractContextKeyframesAsync(
        string videoPath, string outDir, int count = 5, CancellationToken ct = default)
    {
        Directory.CreateDirectory(outDir);
        var duration = await GetMediaDurationAsync(videoPath, ct);
        var frames = new List<string>();
        if (duration <= 0) return frames;

        var step = duration / (count + 1);
        for (int i = 1; i <= count; i++)
        {
            var ts = Inv(step * i, "0.00");
            var framePath = Path.Combine(outDir, $"frame_{i:D2}.jpg");
            await RunProcessAsync(_ffmpegPath, new[]
            {
                "-y", "-ss", ts, "-i", videoPath,
                "-frames:v", "1", "-vf", "scale=640:-1", "-q:v", "4",
                framePath
            }, ct);

            if (File.Exists(framePath))
                frames.Add(framePath);
        }

        return frames;
    }

    /// <summary>
    /// Trích xuất nhanh chuỗi ảnh nhỏ (Filmstrip) bằng 1 lệnh FFmpeg duy nhất để vẽ lên Timeline.
    /// </summary>
    public async Task<List<string>> ExtractFilmstripAsync(
        string videoPath, string workspaceDir, double duration, int targetCount = 18, CancellationToken ct = default)
    {
        var stripDir = Path.Combine(workspaceDir, "filmstrip");
        Directory.CreateDirectory(stripDir);
        if (duration <= 0.1) return new List<string>();

        var count = Math.Clamp(targetCount, 6, 30);
        var fpsRate = Math.Max(0.05, count / duration);
        var outPattern = Path.Combine(stripDir, "thumb_%03d.jpg");

        try
        {
            await RunProcessAsync(_ffmpegPath, new[]
            {
                "-y", "-i", videoPath,
                "-vf", $"fps={Inv(fpsRate, "0.0000")},scale=160:90:force_original_aspect_ratio=increase,crop=160:90",
                "-q:v", "6",
                "-frames:v", count.ToString(CultureInfo.InvariantCulture),
                outPattern
            }, ct);
        }
        catch
        {
            // Không làm gián đoạn nạp video nếu filmstrip lỗi trên codec lạ
            return new List<string>();
        }

        return Directory.GetFiles(stripDir, "thumb_*.jpg")
            .OrderBy(p => p)
            .Select(p => Path.Combine("filmstrip", Path.GetFileName(p)))
            .ToList();
    }

    /// <summary>
    /// Đọc trực tiếp biên độ sóng âm từ file WAV 16kHz 16-bit PCM để vẽ waveform lên Timeline.
    /// </summary>
    public static List<float> ExtractWaveformPeaks(string wav16kPath, int bucketCount = 320)
    {
        var peaks = new List<float>(bucketCount);
        if (!File.Exists(wav16kPath)) return peaks;

        try
        {
            using var fs = File.OpenRead(wav16kPath);
            using var br = new BinaryReader(fs);

            if (fs.Length < 44) return peaks;
            fs.Position = 12; // Bỏ qua "RIFF", fileSize, "WAVE"

            long dataStart = -1;
            int dataSize = 0;

            while (fs.Position + 8 <= fs.Length)
            {
                var chunkId = Encoding.ASCII.GetString(br.ReadBytes(4));
                var chunkSize = br.ReadInt32();
                if (chunkId == "data")
                {
                    dataStart = fs.Position;
                    dataSize = Math.Min(chunkSize, (int)(fs.Length - fs.Position));
                    break;
                }
                if (chunkSize < 0 || fs.Position + chunkSize > fs.Length) break;
                fs.Position += chunkSize;
            }

            if (dataStart < 0 || dataSize < 2) return peaks;

            int totalSamples = dataSize / 2;
            int samplesPerBucket = Math.Max(1, totalSamples / bucketCount);
            fs.Position = dataStart;

            var buffer = new byte[Math.Min(samplesPerBucket * 2, 65536)];
            float globalMax = 0.01f;

            for (int b = 0; b < bucketCount && fs.Position < dataStart + dataSize; b++)
            {
                int remainingBytes = (int)Math.Min(samplesPerBucket * 2L, dataStart + dataSize - fs.Position);
                int maxAbs = 0;

                while (remainingBytes > 1)
                {
                    int toRead = Math.Min(remainingBytes, buffer.Length);
                    if (toRead % 2 != 0) toRead--;
                    int read = fs.Read(buffer, 0, toRead);
                    if (read < 2) break;

                    for (int i = 0; i + 1 < read; i += 2)
                    {
                        short sample = BitConverter.ToInt16(buffer, i);
                        int abs = sample == short.MinValue ? 32767 : Math.Abs(sample);
                        if (abs > maxAbs) maxAbs = abs;
                    }
                    remainingBytes -= read;
                }

                float norm = maxAbs / 32768f;
                if (norm > globalMax) globalMax = norm;
                peaks.Add(norm);
            }

            // Chuẩn hóa nhẹ để sóng âm rõ nét trên Timeline
            for (int i = 0; i < peaks.Count; i++)
                peaks[i] = Math.Clamp(peaks[i] / globalMax, 0.04f, 1.0f);
        }
        catch
        {
            return new List<float>();
        }

        return peaks;
    }

    public async Task<double> TrimSilenceAndConvertAsync(string inAudio, string outWav, CancellationToken ct = default)
    {
        const string af =
            "silenceremove=start_periods=1:start_silence=0.04:start_threshold=-45dB," +
            "areverse," +
            "silenceremove=start_periods=1:start_silence=0.04:start_threshold=-45dB," +
            "areverse";

        await RunProcessAsync(_ffmpegPath, new[]
        {
            "-y", "-i", inAudio,
            "-af", af, "-ar", "44100", "-ac", "2",
            outWav
        }, ct);

        return await GetMediaDurationAsync(outWav, ct);
    }

    public async Task<double> ChangeAudioSpeedAsync(string inWav, string outWav, double ratio, CancellationToken ct = default)
    {
        var safeRatio = Math.Clamp(ratio, 0.5, 2.0);
        await RunProcessAsync(_ffmpegPath, new[]
        {
            "-y", "-i", inWav,
            "-af", $"atempo={Inv(safeRatio)}",
            "-ar", "44100", "-ac", "2",
            outWav
        }, ct);

        return await GetMediaDurationAsync(outWav, ct);
    }

    private readonly record struct WavPcmSlice(
        string FilePath,
        int Channels,
        long DataOffset,
        long StartFrame,
        int FrameCount);

    public async Task BuildDubTrackAsync(
        IEnumerable<SegmentItem> segments,
        string workspaceDir,
        double totalDuration,
        string outDubWav,
        CancellationToken ct = default)
    {
        var validSegs = segments
            .Where(s => !string.IsNullOrWhiteSpace(s.AudioFile) &&
                        File.Exists(Path.Combine(workspaceDir, s.AudioFile)))
            .ToList();

        // Cho phép xuất bản dựng video thuần khi người dùng chưa tạo giọng thuyết minh
        if (validSegs.Count == 0)
        {
            if (File.Exists(outDubWav))
                File.Delete(outDubWav);
            return;
        }

        var legacyScript = Path.Combine(workspaceDir, "build_dub_filter.txt");
        if (File.Exists(legacyScript))
            File.Delete(legacyScript);

        var outDir = Path.GetDirectoryName(outDubWav);
        if (!string.IsNullOrWhiteSpace(outDir))
            Directory.CreateDirectory(outDir);

        const int OutSampleRate = 44100;
        const int OutChannels = 2;
        const int BytesPerFrame = OutChannels * 2;
        const int ChunkFrames = OutSampleRate * 60; // Trộn cuốn chiếu từng khung 60s (~21 MB RAM cố định)

        var tempConvertedFiles = new List<string>();
        try
        {
            var slices = new List<WavPcmSlice>(validSegs.Count);
            foreach (var seg in validSegs)
            {
                ct.ThrowIfCancellationRequested();
                var segPath = Path.Combine(workspaceDir, seg.AudioFile!);
                long startFrame = Math.Max(0L, (long)Math.Round(seg.Start * OutSampleRate));

                if (!TryInspectPcm16Wav(segPath, OutSampleRate, out int ch, out long dataOffset, out int frameCount))
                {
                    var normWav = Path.Combine(Path.GetTempPath(), $"dubstudio_seg_norm_{Guid.NewGuid():N}.wav");
                    tempConvertedFiles.Add(normWav);
                    await RunProcessAsync(_ffmpegPath, new[]
                    {
                        "-y", "-i", segPath,
                        "-vn", "-ar", "44100", "-ac", "2", "-c:a", "pcm_s16le",
                        normWav
                    }, ct);

                    if (!TryInspectPcm16Wav(normWav, OutSampleRate, out ch, out dataOffset, out frameCount))
                        continue;

                    segPath = normWav;
                }

                if (frameCount > 0)
                    slices.Add(new WavPcmSlice(segPath, ch, dataOffset, startFrame, frameCount));
            }

            if (slices.Count == 0)
            {
                if (File.Exists(outDubWav))
                    File.Delete(outDubWav);
                return;
            }

            long maxAllowedFrames = (int.MaxValue - 44) / BytesPerFrame;
            long totalFrames = Math.Clamp(
                (long)Math.Round(Math.Max(0.1, totalDuration) * OutSampleRate),
                1L,
                maxAllowedFrames);
            int totalDataBytes = (int)(totalFrames * BytesPerFrame);

            await using var outFs = new FileStream(outDubWav, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
            WriteWavHeader(outFs, OutSampleRate, OutChannels, totalDataBytes);

            var mixAcc = new int[ChunkFrames * OutChannels];
            var outBuf = new byte[ChunkFrames * BytesPerFrame];
            var readBuf = new byte[65536];

            for (long chunkStart = 0; chunkStart < totalFrames; chunkStart += ChunkFrames)
            {
                ct.ThrowIfCancellationRequested();
                int curFrames = (int)Math.Min(ChunkFrames, totalFrames - chunkStart);
                long chunkEnd = chunkStart + curFrames;
                Array.Clear(mixAcc, 0, curFrames * OutChannels);

                foreach (var slice in slices)
                {
                    long segStart = slice.StartFrame;
                    long segEnd = segStart + slice.FrameCount;
                    if (segEnd <= chunkStart || segStart >= chunkEnd)
                        continue;

                    long overlapStart = Math.Max(chunkStart, segStart);
                    long overlapEnd = Math.Min(chunkEnd, segEnd);
                    int framesToMix = (int)(overlapEnd - overlapStart);
                    if (framesToMix <= 0) continue;

                    long srcFrameOffset = overlapStart - segStart;
                    int dstFrameOffset = (int)(overlapStart - chunkStart);
                    int srcBytesPerFrame = slice.Channels * 2;

                    using var segFs = new FileStream(slice.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    segFs.Seek(slice.DataOffset + srcFrameOffset * srcBytesPerFrame, SeekOrigin.Begin);

                    int framesRemaining = framesToMix;
                    int dstIdx = dstFrameOffset * OutChannels;
                    while (framesRemaining > 0)
                    {
                        int maxFramesInBuf = readBuf.Length / srcBytesPerFrame;
                        int batchFrames = Math.Min(framesRemaining, maxFramesInBuf);
                        int bytesRead = ReadUpTo(segFs, readBuf, batchFrames * srcBytesPerFrame);
                        int actualFrames = bytesRead / srcBytesPerFrame;
                        if (actualFrames <= 0) break;

                        if (slice.Channels == 2)
                        {
                            for (int f = 0; f < actualFrames; f++)
                            {
                                int b = f * 4;
                                short sL = (short)(readBuf[b] | (readBuf[b + 1] << 8));
                                short sR = (short)(readBuf[b + 2] | (readBuf[b + 3] << 8));
                                mixAcc[dstIdx++] += sL;
                                mixAcc[dstIdx++] += sR;
                            }
                        }
                        else
                        {
                            for (int f = 0; f < actualFrames; f++)
                            {
                                int b = f * 2;
                                short sMono = (short)(readBuf[b] | (readBuf[b + 1] << 8));
                                mixAcc[dstIdx++] += sMono;
                                mixAcc[dstIdx++] += sMono;
                            }
                        }

                        framesRemaining -= actualFrames;
                    }
                }

                int totalSamples = curFrames * OutChannels;
                for (int i = 0; i < totalSamples; i++)
                {
                    int clamped = Math.Clamp(mixAcc[i], short.MinValue, short.MaxValue);
                    int b = i * 2;
                    outBuf[b] = (byte)(clamped & 0xFF);
                    outBuf[b + 1] = (byte)((clamped >> 8) & 0xFF);
                }

                await outFs.WriteAsync(outBuf.AsMemory(0, curFrames * BytesPerFrame), ct);
            }
        }
        finally
        {
            foreach (var tmp in tempConvertedFiles)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    private static bool TryInspectPcm16Wav(
        string wavPath,
        int expectedSampleRate,
        out int channels,
        out long dataOffset,
        out int frameCount)
    {
        channels = 0;
        dataOffset = 0;
        frameCount = 0;

        try
        {
            using var fs = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 44) return false;

            using var br = new BinaryReader(fs);
            var riff = Encoding.ASCII.GetString(br.ReadBytes(4));
            _ = br.ReadInt32();
            var wave = Encoding.ASCII.GetString(br.ReadBytes(4));
            if (riff != "RIFF" || wave != "WAVE") return false;

            short audioFormat = 0;
            short bitsPerSample = 0;
            int sampleRate = 0;

            while (fs.Position + 8 <= fs.Length)
            {
                var chunkId = Encoding.ASCII.GetString(br.ReadBytes(4));
                int chunkSize = br.ReadInt32();
                if (chunkSize < 0) return false;

                if (chunkId == "fmt ")
                {
                    if (chunkSize < 16 || fs.Position + chunkSize > fs.Length) return false;
                    long nextPos = fs.Position + chunkSize + (chunkSize & 1);
                    audioFormat = br.ReadInt16();
                    channels = br.ReadInt16();
                    sampleRate = br.ReadInt32();
                    _ = br.ReadInt32(); // byteRate
                    _ = br.ReadInt16(); // blockAlign
                    bitsPerSample = br.ReadInt16();
                    fs.Position = Math.Min(nextPos, fs.Length);
                }
                else if (chunkId == "data")
                {
                    if (audioFormat != 1 ||
                        bitsPerSample != 16 ||
                        sampleRate != expectedSampleRate ||
                        channels is not (1 or 2))
                    {
                        return false;
                    }

                    dataOffset = fs.Position;
                    int availBytes = (int)Math.Min((long)chunkSize, fs.Length - fs.Position);
                    frameCount = availBytes / (channels * 2);
                    return frameCount > 0;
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

    private static void WriteWavHeader(Stream stream, int sampleRate, int channels, int dataBytes)
    {
        using var bw = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        int blockAlign = channels * 2;
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataBytes);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * blockAlign);
        bw.Write((short)blockAlign);
        bw.Write((short)16);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);
    }

    private static int ReadUpTo(Stream stream, byte[] buffer, int count)
    {
        int total = 0;
        while (total < count)
        {
            int read = stream.Read(buffer, total, count - total);
            if (read <= 0) break;
            total += read;
        }
        return total;
    }

    public async Task ExportFinalVideoAsync(
        string sourceVideo,
        string dubWav,
        string outMp4,
        double origVolume = 0.25,
        double dubVolume = 1.0,
        string? separatedBgmWav = null,
        PixelBox? blurBox = null,
        string? burnSubtitleAssPath = null,
        CancellationToken ct = default,
        IEnumerable<VideoClipItem>? videoClips = null,
        ExportOptions? exportOptions = null,
        PixelBox? cropBox = null)
    {
        var opts = exportOptions ?? new ExportOptions();
        var hasOrigAudio = await HasAudioStreamAsync(sourceVideo, ct);
        var orderedClips = videoClips?
            .Where(c => c.SourceEnd > c.SourceStart + 0.02)
            .OrderBy(c => c.TimelineStart)
            .ThenBy(c => c.Id)
            .ToList();

        bool useClipEdits = false;
        if (orderedClips is { Count: > 0 })
        {
            if (orderedClips.Count > 1)
            {
                useClipEdits = true;
            }
            else
            {
                var single = orderedClips[0];
                var sourceDuration = await GetMediaDurationAsync(sourceVideo, ct);
                useClipEdits = single.SourceStart > 0.02
                    || (sourceDuration > 0 && Math.Abs(single.SourceEnd - sourceDuration) > 0.05)
                    || Math.Abs(single.Speed - 1.0) > 0.005
                    || single.IsFlippedH
                    || single.IsMuted
                    || Math.Abs(single.Volume - 1.0) > 0.01
                    || single.FadeInSec > 0.02
                    || single.FadeOutSec > 0.02;
            }
        }

        bool useSeparatedBgm = !useClipEdits
            && !string.IsNullOrWhiteSpace(separatedBgmWav)
            && File.Exists(separatedBgmWav);
        bool hasDub = !string.IsNullOrWhiteSpace(dubWav) && File.Exists(dubWav);
        bool hasBlur = blurBox != null && blurBox.Width >= 8 && blurBox.Height >= 8;
        bool hasCrop = cropBox != null && cropBox.Width >= 32 && cropBox.Height >= 32;
        bool hasHardSub = !string.IsNullOrWhiteSpace(burnSubtitleAssPath) && File.Exists(burnSubtitleAssPath);
        bool hasResize = opts.TargetResolution > 0;
        bool hasCustomFps = opts.TargetFps > 0;

        var filters = new List<string>();
        var inputs = new List<string> { "-y", "-i", sourceVideo };
        int nextInputIdx = 1;

        int bgmInputIdx = -1;
        if (useSeparatedBgm)
        {
            bgmInputIdx = nextInputIdx++;
            inputs.AddRange(new[] { "-i", separatedBgmWav! });
        }

        int dubInputIdx = -1;
        if (hasDub)
        {
            dubInputIdx = nextInputIdx++;
            inputs.AddRange(new[] { "-i", dubWav });
        }

        // 1. Luồng Video (và Audio gốc) sau khi cắt ghép đa đoạn VideoClips
        string vCurrent = "[0:v]";
        string aOrigLabel = "[0:a]";

        if (useClipEdits && orderedClips != null)
        {
            AppendVideoClipsFilters(filters, orderedClips, hasOrigAudio);
            vCurrent = "[v_edited]";
            if (hasOrigAudio)
                aOrigLabel = "[a_edited]";
        }

        // 2. Lớp làm mờ xóa phụ đề gốc (áp trước khi crop/scale để giữ chuẩn tọa độ pixel gốc)
        if (hasBlur)
        {
            int blurRadius = Math.Clamp(Math.Min(blurBox!.Width, blurBox.Height) / 5, 1, 10);
            filters.Add(
                $"{vCurrent}split=2[vbase][vblursrc];" +
                $"[vblursrc]crop={blurBox.Width}:{blurBox.Height}:{blurBox.X}:{blurBox.Y},boxblur={blurRadius}:2[vblurred];" +
                $"[vbase][vblurred]overlay={blurBox.X}:{blurBox.Y}[vblurdone]");
            vCurrent = "[vblurdone]";
        }

        // 2b. Cắt khung hình (Crop) theo vùng người dùng chọn, làm tròn chẵn cho yuv420p
        if (hasCrop)
        {
            int cw = Math.Max(2, (cropBox!.Width / 2) * 2);
            int ch = Math.Max(2, (cropBox.Height / 2) * 2);
            int cx = Math.Max(0, (cropBox.X / 2) * 2);
            int cy = Math.Max(0, (cropBox.Y / 2) * 2);
            filters.Add($"{vCurrent}crop={cw}:{ch}:{cx}:{cy},setsar=1[vcropped]");
            vCurrent = "[vcropped]";
        }

        // 3. Đổi độ phân giải (tính theo cạnh ngắn để giữ đúng cả 16:9 ngang & 9:16 dọc)
        if (hasResize)
        {
            int s = opts.TargetResolution;
            filters.Add(
                $"{vCurrent}scale='if(gt(ih,iw),{s},-2)':'if(gt(ih,iw),-2,{s})':flags=lanczos," +
                "scale=trunc(iw/2)*2:trunc(ih/2)*2[vscaled]");
            vCurrent = "[vscaled]";
        }

        // 4. Đóng phụ đề cứng .ass (áp sau khi scale để chữ sắc nét nhất)
        if (hasHardSub)
        {
            var assEscaped = AssSubtitleGenerator.EscapePathForFfmpegFilter(burnSubtitleAssPath!);
            filters.Add($"{vCurrent}ass='{assEscaped}'[vsubdone]");
            vCurrent = "[vsubdone]";
        }

        // 5. Ép tốc độ khung hình FPS nếu người dùng chọn
        if (hasCustomFps)
        {
            filters.Add($"{vCurrent}fps={opts.TargetFps}[vfpsdone]");
            vCurrent = "[vfpsdone]";
        }

        string videoMap = vCurrent == "[0:v]" ? "0:v:0" : vCurrent;

        // 6. Trộn luồng âm thanh
        string? audioMap = null;
        if (useSeparatedBgm && hasDub)
        {
            filters.Add(
                $"[{bgmInputIdx}:a]volume={Inv(origVolume, "0.00")}[bgm];" +
                $"[{dubInputIdx}:a]volume={Inv(dubVolume, "0.00")}[dub];" +
                "[bgm][dub]amix=inputs=2:duration=first:normalize=0[aout]");
            audioMap = "[aout]";
        }
        else if (useSeparatedBgm)
        {
            filters.Add($"[{bgmInputIdx}:a]volume={Inv(origVolume, "0.00")}[aout]");
            audioMap = "[aout]";
        }
        else if (hasOrigAudio && hasDub)
        {
            filters.Add(
                $"[{dubInputIdx}:a]volume={Inv(dubVolume, "0.00")},asplit=2[dub_sc][dub_mix];" +
                $"{aOrigLabel}volume={Inv(origVolume, "0.00")}[orig];" +
                "[orig][dub_sc]sidechaincompress=threshold=0.02:ratio=6:attack=40:release=250[ducked];" +
                "[ducked][dub_mix]amix=inputs=2:duration=first:normalize=0[aout]");
            audioMap = "[aout]";
        }
        else if (hasOrigAudio)
        {
            filters.Add($"{aOrigLabel}volume={Inv(origVolume, "0.00")}[aout]");
            audioMap = "[aout]";
        }
        else if (hasDub)
        {
            filters.Add($"[{dubInputIdx}:a]volume={Inv(dubVolume, "0.00")}[aout]");
            audioMap = "[aout]";
        }

        // Ghi script bộ lọc ra thư mục Temp (tránh để sót file rác cạnh video xuất) & tự dự phòng cho FFmpeg < 7.1
        string? filterScriptPath = null;
        int filterFlagIdx = -1;
        if (filters.Count > 0)
        {
            filterScriptPath = Path.Combine(Path.GetTempPath(), $"dubstudio_export_filter_{Guid.NewGuid():N}.txt");
            await File.WriteAllTextAsync(filterScriptPath, string.Join(";\n", filters), new UTF8Encoding(false), ct);
            filterFlagIdx = inputs.Count;
            inputs.AddRange(new[] { "-/filter_complex", filterScriptPath });
        }

        inputs.AddRange(new[] { "-map", videoMap });
        if (audioMap != null)
            inputs.AddRange(new[] { "-map", audioMap });

        // Chỉ stream copy khi không dùng bộ lọc nào và không truyền ExportOptions tùy chỉnh
        bool needReencode = videoMap != "0:v:0" || exportOptions != null;
        if (needReencode)
            AppendVideoCodecArgs(inputs, opts);
        else
            inputs.AddRange(new[] { "-c:v", "copy" });

        if (audioMap != null)
        {
            int bitrate = Math.Clamp(opts.AudioBitrateKbps, 96, 320);
            int sampleRate = opts.AudioSampleRate is 48000 ? 48000 : 44100;
            inputs.AddRange(new[] { "-c:a", "aac", "-b:a", $"{bitrate}k", "-ar", sampleRate.ToString(CultureInfo.InvariantCulture) });
        }

        var ext = Path.GetExtension(outMp4).ToLowerInvariant();
        if (ext is ".mp4" or ".mov")
            inputs.AddRange(new[] { "-movflags", "+faststart" });

        var outDir = Path.GetDirectoryName(outMp4);
        if (!string.IsNullOrWhiteSpace(outDir))
            Directory.CreateDirectory(outDir);

        inputs.Add(outMp4);

        try
        {
            await RunProcessAsync(_ffmpegPath, inputs.ToArray(), ct);
        }
        catch (InvalidOperationException ex) when (
            filterFlagIdx >= 0 &&
            (ex.Message.Contains("/filter_complex", StringComparison.OrdinalIgnoreCase) ||
             ex.Message.Contains("Unrecognized option", StringComparison.OrdinalIgnoreCase)))
        {
            inputs[filterFlagIdx] = "-filter_complex_script";
            await RunProcessAsync(_ffmpegPath, inputs.ToArray(), ct);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(filterScriptPath))
            {
                try { if (File.Exists(filterScriptPath)) File.Delete(filterScriptPath); } catch { }
            }
        }
    }

    private static void AppendVideoCodecArgs(List<string> args, ExportOptions opts)
    {
        int crf = Math.Clamp(opts.CrfQuality, 14, 32);
        string preset = string.IsNullOrWhiteSpace(opts.EncodePreset) ? "fast" : opts.EncodePreset;
        string codec = string.IsNullOrWhiteSpace(opts.VideoCodec) ? "libx264" : opts.VideoCodec;

        switch (codec)
        {
            case "libx265":
                args.AddRange(new[] { "-c:v", "libx265", "-preset", preset, "-crf", (crf + 4).ToString(CultureInfo.InvariantCulture), "-tag:v", "hvc1", "-pix_fmt", "yuv420p" });
                break;
            case "h264_nvenc":
                string nvPreset = preset switch { "ultrafast" => "p1", "slow" => "p6", "medium" => "p5", _ => "p4" };
                args.AddRange(new[] { "-c:v", "h264_nvenc", "-preset", nvPreset, "-rc", "vbr", "-cq", crf.ToString(CultureInfo.InvariantCulture), "-b:v", "0", "-pix_fmt", "yuv420p" });
                break;
            case "h264_qsv":
                args.AddRange(new[] { "-c:v", "h264_qsv", "-preset", preset == "ultrafast" ? "veryfast" : preset, "-global_quality", crf.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p" });
                break;
            case "h264_amf":
                string amfQuality = preset switch { "ultrafast" => "speed", "slow" => "quality", _ => "balanced" };
                args.AddRange(new[] { "-c:v", "h264_amf", "-quality", amfQuality, "-rc", "cqp", "-qp_i", crf.ToString(CultureInfo.InvariantCulture), "-qp_p", crf.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p" });
                break;
            default:
                args.AddRange(new[] { "-c:v", "libx264", "-preset", preset, "-crf", crf.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p" });
                break;
        }
    }
    private static void AppendVideoClipsFilters(
        List<string> filters,
        List<VideoClipItem> clips,
        bool hasOrigAudio)
    {
        int n = clips.Count;
        if (n > 1)
        {
            filters.Add($"[0:v]split={n}{string.Concat(Enumerable.Range(0, n).Select(i => $"[vsrc{i}]"))}");
            if (hasOrigAudio)
                filters.Add($"[0:a]asplit={n}{string.Concat(Enumerable.Range(0, n).Select(i => $"[asrc{i}]"))}");
        }

        var concatInputs = new StringBuilder();

        for (int i = 0; i < n; i++)
        {
            var clip = clips[i];
            string vIn = n > 1 ? $"[vsrc{i}]" : "[0:v]";
            string aIn = n > 1 ? $"[asrc{i}]" : "[0:a]";

            double srcStart = Math.Max(0, clip.SourceStart);
            double srcEnd = Math.Max(srcStart + 0.05, clip.SourceEnd);
            double speed = Math.Clamp(clip.Speed, 0.25, 4.0);
            double clipDur = Math.Max(0.1, (srcEnd - srcStart) / speed);
            double fadeIn = Math.Clamp(clip.FadeInSec, 0, clipDur * 0.5);
            double fadeOut = Math.Clamp(clip.FadeOutSec, 0, clipDur * 0.5);

            string sStart = Inv(srcStart);
            string sEnd = Inv(srcEnd);

            var vf = new StringBuilder($"{vIn}trim=start={sStart}:end={sEnd},setpts=PTS-STARTPTS");
            if (Math.Abs(speed - 1.0) > 0.001)
                vf.Append($",setpts={Inv(1.0 / speed, "0.#####")}*PTS");
            if (clip.IsFlippedH)
                vf.Append(",hflip");
            if (fadeIn > 0.02)
                vf.Append($",fade=t=in:st=0:d={Inv(fadeIn, "0.00")}");
            if (fadeOut > 0.02)
                vf.Append($",fade=t=out:st={Inv(Math.Max(0, clipDur - fadeOut), "0.00")}:d={Inv(fadeOut, "0.00")}");
            vf.Append($",setsar=1[vc{i}]");
            filters.Add(vf.ToString());

            concatInputs.Append($"[vc{i}]");

            if (hasOrigAudio)
            {
                var af = new StringBuilder($"{aIn}atrim=start={sStart}:end={sEnd},asetpts=PTS-STARTPTS");
                if (Math.Abs(speed - 1.0) > 0.001)
                    AppendAtempoChain(af, speed);

                double clipVol = clip.IsMuted ? 0.0 : Math.Clamp(clip.Volume, 0.0, 2.0);
                if (clipVol <= 0.001)
                {
                    af.Append(",volume=0");
                }
                else
                {
                    if (Math.Abs(clipVol - 1.0) > 0.01)
                        af.Append($",volume={Inv(clipVol, "0.00")}");
                    if (fadeIn > 0.02)
                        af.Append($",afade=t=in:st=0:d={Inv(fadeIn, "0.00")}");
                    if (fadeOut > 0.02)
                        af.Append($",afade=t=out:st={Inv(Math.Max(0, clipDur - fadeOut), "0.00")}:d={Inv(fadeOut, "0.00")}");
                }

                af.Append($",aformat=sample_rates=44100:channel_layouts=stereo[ac{i}]");
                filters.Add(af.ToString());

                concatInputs.Append($"[ac{i}]");
            }
        }

        if (hasOrigAudio)
            filters.Add($"{concatInputs}concat=n={n}:v=1:a=1[v_edited][a_edited]");
        else
            filters.Add($"{concatInputs}concat=n={n}:v=1:a=0[v_edited]");
    }
    private static void AppendAtempoChain(StringBuilder sb, double speed)
    {
        double remaining = speed;
        while (remaining > 2.0)
        {
            sb.Append(",atempo=2.0");
            remaining /= 2.0;
        }
        while (remaining < 0.5)
        {
            sb.Append(",atempo=0.5");
            remaining /= 0.5;
        }
        if (Math.Abs(remaining - 1.0) > 0.001)
            sb.Append($",atempo={Inv(remaining, "0.####")}");
    }

    public static async Task ExportSrtAsync(
        IEnumerable<SegmentItem> segments, string outSrtPath, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        int idx = 1;
        foreach (var seg in segments)
        {
            var text = string.IsNullOrWhiteSpace(seg.TranslatedText) ? seg.OriginalText : seg.TranslatedText;
            if (string.IsNullOrWhiteSpace(text)) continue;

            sb.AppendLine(idx.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine($"{FormatSrtTime(seg.Start)} --> {FormatSrtTime(seg.End)}");
            sb.AppendLine(text.Trim());
            sb.AppendLine();
            idx++;
        }

        await File.WriteAllTextAsync(outSrtPath, sb.ToString(), new UTF8Encoding(false), ct);
    }

    private static string FormatSrtTime(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2},{ts.Milliseconds:D3}";
    }

    public async Task<string> CreatePreviewProxyAsync(
        string sourceVideo, string workspaceDir, CancellationToken ct = default)
    {
        var proxyPath = Path.Combine(workspaceDir, "preview_wmp.mp4");
        if (File.Exists(proxyPath) && new FileInfo(proxyPath).Length > 10_000)
            return proxyPath;

        await RunProcessAsync(_ffmpegPath, new[]
        {
            "-y", "-i", sourceVideo,
            "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
            "-c:v", "libx264", "-profile:v", "baseline", "-level", "3.1",
            "-preset", "ultrafast", "-crf", "24",
            "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-ar", "44100", "-ac", "2", "-b:a", "128k",
            "-movflags", "+faststart",
            proxyPath
        }, ct);

        return proxyPath;
    }
}
